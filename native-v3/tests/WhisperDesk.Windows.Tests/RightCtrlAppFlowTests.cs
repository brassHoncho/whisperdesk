using System.Collections.Concurrent;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RightCtrlAppFlowTests
{
    [Fact]
    public async Task StaleInitializationReadCannotOverwriteNewerDisable()
    {
        var revision = 1L;
        var read = new TaskCompletionSource<RightCtrlHoldSettingsLoad>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var claims = 0;
        var operation = RightCtrlAppFlow.InitializePreferenceAsync<object>(
            () => read.Task,
            () => Volatile.Read(ref revision) == 1,
            _ => applied++,
            () => { claims++; return new object(); },
            _ => true,
            _ => Task.FromResult(RightCtrlPrepareResult.Prepared),
            _ => throw new InvalidOperationException("stale initialization must not activate"),
            _ => Task.FromResult(RightCtrlStopResult.Stopped));

        try
        {
            Volatile.Write(ref revision, 2);
            var disabled = await RightCtrlAppFlow.SavePreferenceAsync(
                false, 2, () => true,
                () => throw new InvalidOperationException("disable must not prepare"),
                () => throw new InvalidOperationException("disable must not activate"),
                () => { },
                (_, enabled) => Task.FromResult(enabled
                    ? PreferenceWriteResult.SkippedStale : PreferenceWriteResult.Committed),
                () => Task.FromResult(RightCtrlStopResult.Stopped));
            read.TrySetResult(new(new(true), true, null));
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(RightCtrlPreferenceSaveState.Disabled, disabled.State);
            Assert.Equal(RightCtrlPreferenceInitializationState.SkippedStale, result.State);
            Assert.Equal(0, applied);
            Assert.Equal(0, claims);
        }
        finally
        {
            read.TrySetResult(new(new(false), true, null));
            await operation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task InitializationNeverOverwritesAnOwnerThatWonAdmissionDuringRead()
    {
        var currentOwner = new object();
        object? owned = currentOwner;
        var read = new TaskCompletionSource<RightCtrlHoldSettingsLoad>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var claims = 0;
        var operation = RightCtrlAppFlow.InitializePreferenceAsync<object>(
            () => read.Task,
            () => true,
            _ => applied++,
            () =>
            {
                claims++;
                if (owned is not null) return null;
                owned = new object();
                return owned;
            },
            candidate => ReferenceEquals(currentOwner, candidate),
            _ => Task.FromResult(RightCtrlPrepareResult.Prepared),
            _ => throw new InvalidOperationException("unowned initialization must not activate"),
            _ => Task.FromResult(RightCtrlStopResult.Stopped));

        try
        {
            read.TrySetResult(new(new(true), true, null));
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(RightCtrlPreferenceInitializationState.Unavailable, result.State);
            Assert.Equal(1, applied);
            Assert.Equal(1, claims);
            Assert.Same(currentOwner, owned);
        }
        finally
        {
            read.TrySetResult(new(new(false), true, null));
            await operation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task LateInitializationPreparationCannotActivateAfterRevisionChanges()
    {
        var revision = 1L;
        var owner = new object();
        var preparation = new TaskCompletionSource<RightCtrlPrepareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activations = 0;
        var stops = 0;
        var operation = RightCtrlAppFlow.InitializePreferenceAsync<object>(
            () => Task.FromResult(new RightCtrlHoldSettingsLoad(new(true), true, null)),
            () => Volatile.Read(ref revision) == 1,
            _ => { },
            () => owner,
            candidate => ReferenceEquals(owner, candidate),
            _ => preparation.Task,
            _ => activations++,
            _ => { stops++; return Task.FromResult(RightCtrlStopResult.Stopped); });

        try
        {
            Volatile.Write(ref revision, 2);
            preparation.TrySetResult(RightCtrlPrepareResult.Prepared);
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(RightCtrlPreferenceInitializationState.SkippedStale, result.State);
            Assert.Equal(0, activations);
            Assert.Equal(1, stops);
        }
        finally
        {
            preparation.TrySetResult(RightCtrlPrepareResult.Unavailable);
            await operation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public void AdvancedSaveRemainsUnavailableUntilInitializationSettles()
    {
        Assert.False(RightCtrlAppFlow.CanSavePreference(
            initializationPending: true, saveBusy: false, configurationAvailable: true,
            runtimeHealthy: false, ownerAvailable: true));
        Assert.True(RightCtrlAppFlow.CanSavePreference(
            initializationPending: false, saveBusy: false, configurationAvailable: true,
            runtimeHealthy: false, ownerAvailable: true));
    }

    [Fact]
    public void ShutdownDispatcherConsumesTerminalReceiptAfterLifetimeCloseWithoutPressAdmission()
    {
        UiThreadPump.Run(async () =>
        {
            var dispatcher = new FakeDispatcher { AutoRun = false };
            var hotkeyNative = new FakeHotkeyNative();
            var timer = new FakeHotkeyTimer();
            var actions = new List<HotkeyAction>();
            var service = new HotkeyService((nint)37, hotkeyNative, dispatcher, timer, () => 100,
                actions.Add, _ => { });
            var native = new FakeRightCtrlNative();
            var watchdog = new FakeRightCtrlWatchdog();
            var ownership = new FakeRightCtrlOwnership();
            var timeout = new FakeTimeout();
            var acceptingWork = true;
            var pressDeliveries = 0;
            Func<RightCtrlHoldReceipt, bool> stableTerminalConsumer = service.EndExternalHold;
            var adapter = new RightCtrlInputAdapter(
                native, watchdog, dispatcher, () => 100, service.CaptureExternalAdmission,
                receipt =>
                {
                    pressDeliveries++;
                    return acceptingWork && service.TryBeginExternalHold(receipt);
                },
                stableTerminalConsumer,
                _ => { }, ownership, timeout.WaitAsync);

            try
            {
                Assert.True(service.Install());
                Assert.Equal(RightCtrlPrepareResult.Prepared,
                    await adapter.PrepareAsync().WaitAsync(TimeSpan.FromSeconds(2)));
                adapter.Activate();
                await native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
                await EventuallyAsync(() => adapter.Status == RightCtrlInputStatus.Ready);
                await native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
                native.SelectedSample = unchecked((short)0x8000);
                watchdog.Tick();
                await native.BarrierAsync();
                await EventuallyAsync(() => dispatcher.PendingCount != 0);
                Assert.Equal(0, pressDeliveries);
                Assert.Empty(actions);

                acceptingWork = false;
                service.Dispose();
                Assert.True(timer.Stopped);
                timeout.Release();
                Assert.Equal(RightCtrlStopResult.CleanupPending,
                    await adapter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.False(adapter.Completion.IsCompleted);
                Assert.True(adapter.HasRetainedReceipt);

                dispatcher.RunAll();
                await adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(adapter.HasRetainedReceipt);
                Assert.Equal(0, pressDeliveries);
                Assert.Empty(actions);
                Assert.False(service.CaptureExternalAdmission().CanStart);
            }
            finally
            {
                acceptingWork = false;
                service.Dispose();
                timeout.Release();
                dispatcher.AutoRun = true;
                dispatcher.RunAll();
                adapter.RetryCleanup();
                _ = await adapter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
                dispatcher.RunAll();
                adapter.RetryCleanup();
                await adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
                dispatcher.RunAll();
                native.DrainMailbox();
            }
        });
    }

    [Fact]
    public void MissingPreferenceIsValidAndOffByDefault()
    {
        var loaded = RightCtrlHoldSettings.FromSettings(new Dictionary<string, string?>());

        Assert.False(loaded.Settings.Enabled);
        Assert.True(loaded.IsValid);
        Assert.Null(loaded.Error);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void LiteralPreferenceValuesRoundTripWithoutChangingStandardShortcutKeys(string raw, bool enabled)
    {
        var loaded = RightCtrlHoldSettings.FromSettings(new Dictionary<string, string?>
        {
            [RightCtrlHoldSettings.EnabledKey] = raw
        });

        Assert.True(loaded.IsValid);
        Assert.Equal(enabled, loaded.Settings.Enabled);
        var stored = loaded.Settings.ToSettings();
        Assert.Single(stored);
        Assert.Equal(raw, stored[RightCtrlHoldSettings.EnabledKey]);
        Assert.DoesNotContain(RecordingShortcutSettings.EnabledKey, stored.Keys);
    }

    [Theory]
    [InlineData("True")]
    [InlineData(" true")]
    [InlineData("1")]
    [InlineData("")]
    public void InvalidPreferenceIsOffWithCoarseError(string raw)
    {
        var loaded = RightCtrlHoldSettings.FromSettings(new Dictionary<string, string?>
        {
            [RightCtrlHoldSettings.EnabledKey] = raw
        });

        Assert.False(loaded.Settings.Enabled);
        Assert.False(loaded.IsValid);
        Assert.Equal("The saved Right Ctrl hold preference is invalid. It remains off until you save it again.", loaded.Error);
    }

    [Fact]
    public async Task FinalCurrentRejectionDoesNotStartOrCancel()
    {
        var calls = new List<string>();

        await RightCtrlAppFlow.StartAndBindAsync(
            () => false,
            () => { calls.Add("start"); return Task.CompletedTask; },
            () => throw new InvalidOperationException("snapshot must not run"),
            _ => throw new InvalidOperationException("bind must not run"),
            () => { calls.Add("cancel"); return Task.CompletedTask; },
            () => calls.Add("accepted"));

        Assert.Empty(calls);
    }

    [Fact]
    public async Task RevocationInsideStartRequestsMatchingCancellationBeforeBlockedStartSettles()
    {
        var recordingId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var currentChecks = 0;
        var start = NewSignal();
        var cancelCalled = NewSignal();
        var cancel = NewSignal();

        var operation = RightCtrlAppFlow.StartAndBindAsync(
            () => Interlocked.Increment(ref currentChecks) == 1,
            () => start.Task,
            () => new(recordingId, attemptId, SessionState.Starting, 1),
            _ => throw new InvalidOperationException("revoked work must not bind"),
            () => { cancelCalled.TrySetResult(); return cancel.Task; },
            () => throw new InvalidOperationException("revoked work must not render"));

        await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(operation.IsCompleted);
        start.TrySetResult();
        cancel.TrySetResult();
        await operation;
    }

    [Fact]
    public async Task BindingRejectionCancelsOnlyTheCapturedRecordingAndAttempt()
    {
        var recordingId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var snapshot = new RecorderSnapshot(recordingId, attemptId, SessionState.Starting, 1);
        var cancelCalls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => Task.CompletedTask,
            () => snapshot,
            _ => false,
            () => { cancelCalls++; return Task.CompletedTask; },
            () => throw new InvalidOperationException("rejected work must not render")));

        Assert.Equal(1, cancelCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ChangedRecordingOrAttemptIsNeverCancelled(bool changeRecording, bool changeAttempt)
    {
        var captured = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        var changed = captured with
        {
            RecordingId = changeRecording ? Guid.NewGuid() : captured.RecordingId,
            AttemptId = changeAttempt ? Guid.NewGuid() : captured.AttemptId,
            Revision = 2
        };
        var reads = 0;
        var cancelCalls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => Task.CompletedTask,
            () => Interlocked.Increment(ref reads) == 1 ? captured : changed,
            _ => false,
            () => { cancelCalls++; return Task.CompletedTask; },
            () => { }));

        Assert.Equal(0, cancelCalls);
    }

    [Fact]
    public async Task BindingThrowAndStartFaultAreBothObservedAfterMatchingCancellation()
    {
        var snapshot = StartingSnapshot();
        var startError = new InvalidOperationException("start failed");
        var bindError = new ApplicationException("bind failed");
        var start = NewSignal();
        var cancelCalls = 0;

        var operation = RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => start.Task,
            () => snapshot,
            _ => throw bindError,
            () => { cancelCalls++; return Task.CompletedTask; },
            () => { });
        start.TrySetException(startError);

        var error = await Assert.ThrowsAsync<AggregateException>(() => operation);
        Assert.Contains(startError, error.InnerExceptions);
        Assert.Contains(bindError, error.InnerExceptions);
        Assert.Equal(1, cancelCalls);
    }

    [Fact]
    public async Task StartAndCleanupFaultsAreBothObserved()
    {
        var snapshot = StartingSnapshot();
        var startError = new InvalidOperationException("start failed");
        var cancelError = new ApplicationException("cancel failed");

        var error = await Assert.ThrowsAsync<AggregateException>(() => RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => Task.FromException(startError),
            () => snapshot,
            _ => false,
            () => Task.FromException(cancelError),
            () => { }));

        Assert.Contains(startError, error.InnerExceptions);
        Assert.Contains(cancelError, error.InnerExceptions);
    }

    [Fact]
    public async Task ManualStartBindsAndRendersThenAwaitsStartedTask()
    {
        var snapshot = StartingSnapshot();
        var start = NewSignal();
        var calls = new List<string>();

        var operation = RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => { calls.Add("start"); return start.Task; },
            () => { calls.Add("snapshot"); return snapshot; },
            current => { calls.Add("bind"); return current == snapshot; },
            () => throw new InvalidOperationException("successful start must not cancel"),
            () => calls.Add("accepted"));

        Assert.Equal(new[] { "start", "snapshot", "bind", "accepted" }, calls);
        Assert.False(operation.IsCompleted);
        start.TrySetResult();
        await operation;
    }

    [Fact]
    public async Task AcceptedCallbackFailureRequestsMatchingCleanup()
    {
        var snapshot = StartingSnapshot();
        var acceptedError = new InvalidOperationException("accepted failed");
        var cancelCalls = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => Task.CompletedTask,
            () => snapshot,
            _ => true,
            () => { cancelCalls++; return Task.CompletedTask; },
            () => throw acceptedError));

        Assert.Same(acceptedError, error);
        Assert.Equal(1, cancelCalls);
    }

    [Fact]
    public async Task MissingInitialIdsSurfacesFailureWithoutBlindCancellationAndStillObservesStart()
    {
        var start = NewSignal();
        var operation = RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => start.Task,
            () => new(null, Guid.NewGuid(), SessionState.Starting, 1),
            _ => true,
            () => throw new InvalidOperationException("ownership is uncertain"),
            () => { });

        Assert.False(operation.IsCompleted);
        start.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
    }

    [Fact]
    public async Task ThrowingInitialSnapshotSurfacesItsFailureAndStillObservesStart()
    {
        var start = NewSignal();
        var snapshotError = new InvalidOperationException("snapshot failed");
        var operation = RightCtrlAppFlow.StartAndBindAsync(
            () => true,
            () => start.Task,
            () => throw snapshotError,
            _ => true,
            () => throw new InvalidOperationException("ownership is uncertain"),
            () => { });

        Assert.False(operation.IsCompleted);
        start.TrySetResult();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        Assert.Same(snapshotError, error);
    }

    [Fact]
    public async Task EnablePreparesPersistsAndActivatesInOrder()
    {
        var order = new List<string>();

        var result = await RightCtrlAppFlow.SavePreferenceAsync(
            enabled: true,
            revision: 7,
            isCurrent: () => true,
            prepare: () => { order.Add("prepare"); return Task.FromResult(RightCtrlPrepareResult.Prepared); },
            activate: () => order.Add("activate"),
            deactivate: () => order.Add("deactivate"),
            persistIfCurrent: (revision, enabled) =>
            {
                order.Add($"persist:{revision}:{enabled}");
                return Task.FromResult(PreferenceWriteResult.Committed);
            },
            stop: () => { order.Add("stop"); return Task.FromResult(RightCtrlStopResult.Stopped); });

        Assert.Equal(new[] { "prepare", "persist:7:True", "activate" }, order);
        Assert.Equal(RightCtrlPreferenceSaveState.Enabled, result.State);
        Assert.True(result.CommittedPreference);
        Assert.True(result.RuntimeActive);
        Assert.False(result.CleanupPending);
    }

    [Fact]
    public async Task UnavailablePreparationStopsCandidateWithoutWritingPreference()
    {
        var writes = 0;
        var stops = 0;

        var result = await RightCtrlAppFlow.SavePreferenceAsync(
            true, 1, () => true,
            () => Task.FromResult(RightCtrlPrepareResult.Unavailable),
            () => throw new InvalidOperationException("must not activate"),
            () => { },
            (_, _) => { writes++; return Task.FromResult(PreferenceWriteResult.Committed); },
            () => { stops++; return Task.FromResult(RightCtrlStopResult.CleanupPending); });

        Assert.Equal(0, writes);
        Assert.Equal(1, stops);
        Assert.Equal(RightCtrlPreferenceSaveState.Unavailable, result.State);
        Assert.Null(result.CommittedPreference);
        Assert.False(result.RuntimeActive);
        Assert.True(result.CleanupPending);
    }

    [Fact]
    public async Task EnablePersistenceFailureStopsCandidateAndKeepsPriorCommittedState()
    {
        var saveError = new IOException("disk failed");
        var stops = 0;

        var result = await RightCtrlAppFlow.SavePreferenceAsync(
            true, 1, () => true,
            () => Task.FromResult(RightCtrlPrepareResult.Prepared),
            () => throw new InvalidOperationException("must not activate"),
            () => { },
            (_, _) => Task.FromException<PreferenceWriteResult>(saveError),
            () => { stops++; return Task.FromResult(RightCtrlStopResult.Stopped); });

        Assert.Equal(1, stops);
        Assert.Equal(RightCtrlPreferenceSaveState.EnableSaveFailed, result.State);
        Assert.Null(result.CommittedPreference);
        Assert.Same(saveError, result.Error);
    }

    [Fact]
    public async Task ActivationFailureKeepsCommittedTrueAndStopsRuntime()
    {
        var activationError = new InvalidOperationException("activation failed");

        var result = await RightCtrlAppFlow.SavePreferenceAsync(
            true, 1, () => true,
            () => Task.FromResult(RightCtrlPrepareResult.Prepared),
            () => throw activationError,
            () => { },
            (_, _) => Task.FromResult(PreferenceWriteResult.Committed),
            () => Task.FromResult(RightCtrlStopResult.Stopped));

        Assert.Equal(RightCtrlPreferenceSaveState.EnabledSavedButUnavailable, result.State);
        Assert.True(result.CommittedPreference);
        Assert.False(result.RuntimeActive);
        Assert.Same(activationError, result.Error);
    }

    [Fact]
    public async Task DisableRevokesAndStartsCleanupBeforeWaitingForFalsePersistence()
    {
        var write = new TaskCompletionSource<PreferenceWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();

        var operation = RightCtrlAppFlow.SavePreferenceAsync(
            false, 9, () => true,
            () => throw new InvalidOperationException("disable must not prepare"),
            () => throw new InvalidOperationException("disable must not activate"),
            () => order.Add("deactivate"),
            (_, enabled) => { order.Add($"persist:{enabled}"); return write.Task; },
            () => { order.Add("stop"); return Task.FromResult(RightCtrlStopResult.Stopped); });

        Assert.Equal(new[] { "deactivate", "stop", "persist:False" }, order);
        Assert.False(operation.IsCompleted);
        write.TrySetResult(PreferenceWriteResult.Committed);
        var result = await operation;
        Assert.Equal(RightCtrlPreferenceSaveState.Disabled, result.State);
        Assert.False(result.CommittedPreference);
        Assert.False(result.RuntimeActive);
    }

    [Fact]
    public async Task FailedFalseWriteNeverReactivatesRuntime()
    {
        var saveError = new IOException("disk failed");
        var deactivated = false;

        var result = await RightCtrlAppFlow.SavePreferenceAsync(
            false, 2, () => true,
            () => throw new InvalidOperationException("disable must not prepare"),
            () => throw new InvalidOperationException("disable must not activate"),
            () => deactivated = true,
            (_, _) => Task.FromException<PreferenceWriteResult>(saveError),
            () => Task.FromResult(RightCtrlStopResult.Stopped));

        Assert.True(deactivated);
        Assert.Equal(RightCtrlPreferenceSaveState.DisabledSessionSaveFailed, result.State);
        Assert.Null(result.CommittedPreference);
        Assert.False(result.RuntimeActive);
        Assert.Same(saveError, result.Error);
    }

    [Fact]
    public async Task DisableAdmittedBeforeCloseFinishesPendingFalseWrite()
    {
        var writeEntered = NewSignal();
        var releaseWrite = NewSignal();
        var closing = false;

        var operation = RightCtrlAppFlow.SavePreferenceAsync(
            false, 3, () => !closing,
            () => throw new InvalidOperationException("disable must not prepare"),
            () => throw new InvalidOperationException("disable must not activate"),
            () => { },
            async (_, enabled) =>
            {
                Assert.False(enabled);
                writeEntered.TrySetResult();
                await releaseWrite.Task;
                return PreferenceWriteResult.Committed;
            },
            () => Task.FromResult(RightCtrlStopResult.Stopped));

        await writeEntered.Task;
        closing = true;
        releaseWrite.TrySetResult();
        var result = await operation;

        Assert.Equal(RightCtrlPreferenceSaveState.Disabled, result.State);
        Assert.False(result.CommittedPreference);
        Assert.False(result.RuntimeActive);
    }

    [Fact]
    public async Task DisableDuringBlockedPreparationWritesFalseAndLateEnableSkipsTrueAndActivation()
    {
        var revision = 1L;
        var preparation = new TaskCompletionSource<RightCtrlPrepareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<bool>();
        var activations = 0;
        Task<PreferenceWriteResult> Persist(long captured, bool enabled)
        {
            if (captured != Volatile.Read(ref revision)) return Task.FromResult(PreferenceWriteResult.SkippedStale);
            writes.Add(enabled);
            return Task.FromResult(PreferenceWriteResult.Committed);
        }

        var enable = RightCtrlAppFlow.SavePreferenceAsync(
            true, 1, () => Volatile.Read(ref revision) == 1,
            () => preparation.Task,
            () => activations++, () => { }, Persist,
            () => Task.FromResult(RightCtrlStopResult.Stopped));
        Volatile.Write(ref revision, 2);
        var disable = RightCtrlAppFlow.SavePreferenceAsync(
            false, 2, () => true,
            () => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(),
            () => { }, Persist,
            () => Task.FromResult(RightCtrlStopResult.Stopped));

        var disabled = await disable;
        preparation.TrySetResult(RightCtrlPrepareResult.Prepared);
        var staleEnable = await enable;

        Assert.Equal(new[] { false }, writes);
        Assert.Equal(0, activations);
        Assert.Equal(RightCtrlPreferenceSaveState.Disabled, disabled.State);
        Assert.Equal(RightCtrlPreferenceSaveState.SkippedStale, staleEnable.State);
    }

    [Fact]
    public async Task CloseAfterCommittedEnablePreventsActivationAndReportsSavedUnavailable()
    {
        var current = true;
        var writeEntered = NewSignal();
        var releaseWrite = NewSignal();
        var activations = 0;

        var operation = RightCtrlAppFlow.SavePreferenceAsync(
            true, 1, () => current,
            () => Task.FromResult(RightCtrlPrepareResult.Prepared),
            () => activations++, () => { },
            async (_, _) => { writeEntered.TrySetResult(); await releaseWrite.Task; return PreferenceWriteResult.Committed; },
            () => Task.FromResult(RightCtrlStopResult.Stopped));

        await writeEntered.Task;
        current = false;
        releaseWrite.TrySetResult();
        var result = await operation;

        Assert.Equal(0, activations);
        Assert.True(result.CommittedPreference);
        Assert.Equal(RightCtrlPreferenceSaveState.EnabledSavedButUnavailable, result.State);
    }

    private static RecorderSnapshot StartingSnapshot() =>
        new(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static RightCtrlNativeKeyboardEvent Key(int virtualKey, int scanCode, bool up, bool extended)
    {
        var flags = (extended ? 0x01u : 0) | (up ? 0x80u : 0);
        return new((uint)virtualKey, (uint)scanCode, flags, up ? 0x101u : 0x100u);
    }

    private static async Task EventuallyAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Bounded condition was not reached.");
            await Task.Yield();
        }
    }

    private sealed class FakeTimeout
    {
        private readonly TaskCompletionSource _source = NewSignal();
        internal Task WaitAsync(TimeSpan _) => _source.Task;
        internal void Release() => _source.TrySetResult();
    }

    private sealed class FakeRightCtrlWatchdog : IRightCtrlWatchdog
    {
        private Action? _tick;
        internal void Tick() => _tick?.Invoke();
        public void Start(TimeSpan interval, Action tick) => _tick = tick;
        public void Stop() { }
        public bool Drain(TimeSpan timeout) => true;
        public void Dispose() => _tick = null;
    }

    private sealed class FakeDispatcher : IHotkeyDispatcher
    {
        private readonly Queue<Action> _pending = new();
        internal bool AutoRun;
        internal int PendingCount { get { lock (_pending) return _pending.Count; } }
        public bool TryEnqueue(Action action)
        {
            if (AutoRun) action();
            else lock (_pending) _pending.Enqueue(action);
            return true;
        }
        internal void RunAll()
        {
            while (true)
            {
                Action? action;
                lock (_pending) action = _pending.Count == 0 ? null : _pending.Dequeue();
                if (action is null) return;
                action();
            }
        }
    }

    private sealed class FakeRightCtrlOwnership : IRightCtrlOwnership
    {
        private object? _owner;
        public bool TryAcquire(object owner)
        {
            if (_owner is not null) return false;
            _owner = owner;
            return true;
        }
        public void Release(object owner)
        {
            if (ReferenceEquals(_owner, owner)) _owner = null;
        }
    }

    private sealed class FakeRightCtrlNative : IRightCtrlNative
    {
        private readonly BlockingCollection<RightCtrlNativeMessage> _messages = [];
        private readonly ConcurrentDictionary<nint, RightCtrlNativeKeyboardEvent> _events = [];
        private readonly ConcurrentDictionary<nint, TaskCompletionSource> _barriers = [];
        private RightCtrlWindowCallback? _window;
        private RightCtrlKeyboardCallback? _hook;
        private long _id;
        internal short SelectedSample = unchecked((short)0x8000);

        public NativeCall<nint> CreateHiddenWindow(RightCtrlWindowCallback callback)
        { _window = callback; return NativeCall<nint>.Success((nint)7); }
        public NativeCall RegisterSessionNotifications(nint hwnd) => NativeCall.Success();
        public NativeCall<nint> GetOwnerDesktop() => NativeCall<nint>.Success((nint)8);
        public NativeTriState IsInputDesktop(nint desktop) => NativeTriState.Yes;
        public NativeCall<nint> InstallKeyboardHook(RightCtrlKeyboardCallback callback)
        { _hook = callback; return NativeCall<nint>.Success((nint)9); }
        public int GetMessage(out RightCtrlNativeMessage message)
        { message = _messages.Take(); return message.Message == uint.MaxValue ? 0 : 1; }
        public void DispatchMessage(RightCtrlNativeMessage message)
        {
            if (message.Message == 0x7FFF0001)
            {
                try { _hook!(0, message.WParam, message.LParam); }
                finally { _events.TryRemove(message.LParam, out _); }
            }
            else if (message.Message == 0x7FFF0002)
            {
                if (_barriers.TryRemove(message.LParam, out var barrier)) barrier.TrySetResult();
            }
            else _window?.Invoke(message.Hwnd, message.Message, message.WParam, message.LParam);
        }
        public nint DefWindowProcedure(nint hwnd, uint message, nint wParam, nint lParam) => 0;
        public NativeCall PostControl(nint hwnd)
        { _messages.Add(new(hwnd, RightCtrlInputAdapter.WmControl, 0, 0)); return NativeCall.Success(); }
        public void PostQuit() => _messages.Add(new(0, uint.MaxValue, 0, 0));
        public RightCtrlNativeKeyboardEvent ReadKeyboardEvent(nint pointer) => _events[pointer];
        public nint CallNext(int code, nint wParam, nint lParam) => 0;
        public NativeCall Unhook(nint handle) => NativeCall.Success();
        public NativeCall UnregisterSessionNotifications(nint hwnd) => NativeCall.Success();
        public NativeCall DestroyWindow(nint hwnd) => NativeCall.Success();
        public NativeCall UnregisterWindowClass() => NativeCall.Success();
        public short SampleKey(int virtualKey) => virtualKey is 0x11 or 0xA3 ? SelectedSample : (short)0;
        public NativeKeyboardSample SampleInitialKeyboard() => new(true, new KeyOccupancy());

        internal Task SendKeyAsync(RightCtrlNativeKeyboardEvent input)
        {
            var id = (nint)Interlocked.Increment(ref _id);
            _events[id] = input;
            _messages.Add(new(0, 0x7FFF0001, (nint)input.Message, id));
            return BarrierAsync();
        }
        internal async Task BarrierAsync()
        {
            var barrier = NewSignal();
            var id = (nint)Interlocked.Increment(ref _id);
            _barriers[id] = barrier;
            _messages.Add(new(0, 0x7FFF0002, 0, id));
            await barrier.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        internal void DrainMailbox()
        {
            while (_messages.TryTake(out var message))
            {
                _events.TryRemove(message.LParam, out _);
                if (_barriers.TryRemove(message.LParam, out var barrier)) barrier.TrySetCanceled();
            }
            Assert.Empty(_events);
            Assert.Empty(_barriers);
        }
    }

    private sealed class FakeHotkeyNative : IHotkeyNative
    {
        public bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId) => true;
        public bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId) => true;
        public bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey) => true;
        public bool UnregisterHotKey(nint hwnd, int id) => true;
        public nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam) => 0;
        public uint GetMessageTime() => 0;
        public uint GetTickCount() => 0;
        public short GetAsyncKeyState(int virtualKey) => 0;
    }

    private sealed class FakeHotkeyTimer : IHotkeyTimer
    {
        internal bool Stopped { get; private set; }
        public void Start(TimeSpan interval, Action tick) => Stopped = false;
        public void Stop() => Stopped = true;
    }

    private sealed class UiThreadPump : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));

        internal static void Run(Func<Task> action)
        {
            Exception? failure = null;
            using var finished = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                var pump = new UiThreadPump();
                SetSynchronizationContext(pump);
                Task task;
                try { task = action(); }
                catch (Exception error) { failure = error; finished.Set(); return; }
                while (!task.IsCompleted)
                {
                    var work = pump._queue.Take();
                    work.Callback(work.State);
                }
                try { task.GetAwaiter().GetResult(); }
                catch (Exception error) { failure = error; }
                finally { finished.Set(); }
            }) { IsBackground = true, Name = "Right Ctrl App flow test UI thread" };
            thread.Start();
            Assert.True(finished.Wait(TimeSpan.FromSeconds(10)), "The managed UI-thread test pump timed out.");
            if (failure is not null) throw new Xunit.Sdk.XunitException("Managed UI-thread test failed", failure);
        }
    }
}
