using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RightCtrlInputAdapterTests
{
    [Fact]
    public async Task Status_changes_notify_without_watchdog_and_observer_fault_does_not_break_input()
    {
        var notices = 0;
        await using var fixture = new Fixture(() =>
        {
            Interlocked.Increment(ref notices);
            throw new InvalidOperationException("Synthetic presentation failure.");
        });
        Assert.Equal(RightCtrlPrepareResult.Prepared, await fixture.Adapter.PrepareAsync());
        fixture.Adapter.Activate();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
        Assert.True(Volatile.Read(ref notices) > 0);
        Assert.Equal(0, fixture.Watchdog.StartCalls);
        Assert.Empty(fixture.Errors);
    }

    [Fact]
    public async Task Idle_has_no_watchdog_and_each_gesture_rearms_until_end_acknowledgement()
    {
        await using var fixture = await Fixture.ReadyAsync();
        Assert.Equal(0, fixture.Watchdog.StartCalls);
        Assert.False(fixture.Watchdog.Armed);
        for (var gesture = 1; gesture <= 2; gesture++)
        {
            await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
            Assert.True(fixture.Watchdog.Armed);
            Assert.Equal(gesture, fixture.Watchdog.StartCalls);
            fixture.Native.SelectedSample = unchecked((short)0x8000);
            fixture.Watchdog.Tick();
            await EventuallyAsync(() => fixture.Presses.Count == gesture);
            fixture.Dispatcher.AutoRun = false;
            await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
            Assert.True(fixture.Adapter.HasRetainedReceipt);
            Assert.True(fixture.Watchdog.Armed);
            fixture.Dispatcher.AutoRun = true;
            fixture.Dispatcher.RunAll();
            await EventuallyAsync(() => !fixture.Adapter.HasRetainedReceipt);
            Assert.False(fixture.Watchdog.Armed);
        }
    }

    [Fact]
    public async Task Callback_from_retired_gesture_cannot_supply_evidence_to_next_gesture()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        var staleCallback = fixture.Watchdog.CurrentTick!;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => !fixture.Adapter.HasRetainedReceipt);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        staleCallback();
        Assert.Empty(fixture.Presses);
        Assert.True(fixture.Adapter.CurrentReceipt!.IsActive);
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Presses.Count == 1);
    }

    [Fact]
    public void System_watchdog_reuses_one_timer_across_idle_disarm_and_rearm()
    {
        var type = typeof(RightCtrlInputAdapter).GetNestedType("SystemRightCtrlWatchdog", BindingFlags.NonPublic)!;
        var watchdog = (IRightCtrlWatchdog)Activator.CreateInstance(type)!;
        var timerField = type.GetField("_timer", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            watchdog.Start(TimeSpan.FromHours(1), () => { });
            var timer = timerField.GetValue(watchdog);
            watchdog.Stop();
            watchdog.Start(TimeSpan.FromHours(1), () => { });
            Assert.Same(timer, timerField.GetValue(watchdog));
            watchdog.Stop();
            Assert.True(watchdog.Drain(TimeSpan.FromSeconds(2)));
            Assert.Throws<ObjectDisposedException>(() => watchdog.Start(TimeSpan.FromHours(1), () => { }));
        }
        finally { watchdog.Dispose(); }
    }

    [Fact]
    public void DestroyWindow_import_names_the_real_user32_export_without_invoking_it()
    {
        var method = typeof(Win32RightCtrlNative).GetMethod("DestroyWindowNative",
            BindingFlags.NonPublic | BindingFlags.Static);

        var import = Assert.IsType<DllImportAttribute>(method?.GetCustomAttribute(typeof(DllImportAttribute)));
        Assert.Equal("DestroyWindow", import.EntryPoint);
    }

    [Fact]
    public void System_watchdog_stop_and_drain_are_idempotent_after_a_timed_out_drain()
    {
        var type = typeof(RightCtrlInputAdapter).GetNestedType("SystemRightCtrlWatchdog", BindingFlags.NonPublic);
        Assert.NotNull(type);
        var watchdog = Assert.IsAssignableFrom<IRightCtrlWatchdog>(Activator.CreateInstance(type));
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        try
        {
            watchdog.Start(TimeSpan.FromMilliseconds(1), () =>
            {
                entered.Set();
                release.Wait();
            });
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            watchdog.Stop();
            Assert.False(watchdog.Drain(TimeSpan.Zero));
            Assert.False(release.IsSet);

            watchdog.Stop();
            release.Set();
            Assert.True(watchdog.Drain(TimeSpan.FromSeconds(2)));
            Assert.True(watchdog.Drain(TimeSpan.Zero));
            watchdog.Stop();
        }
        finally
        {
            release.Set();
            _ = watchdog.Drain(TimeSpan.FromSeconds(2));
            watchdog.Dispose();
            watchdog.Dispose();
            watchdog.Stop();
        }
    }

    [Fact]
    public async Task Prepare_is_inert_until_a_real_selected_release_arms_activation()
    {
        await using var fixture = new Fixture();
        Assert.Equal(RightCtrlPrepareResult.Prepared, await fixture.Adapter.PrepareAsync());
        Assert.Equal(RightCtrlInputStatus.ObservationOnly, fixture.Adapter.Status);

        fixture.Adapter.Activate();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);

        Assert.Empty(fixture.Presses);
        Assert.Equal(2, fixture.Native.SeedCalls);
        Assert.True(fixture.Native.WindowWasTopLevelNonActivating);
        Assert.True(fixture.Native.SessionRegisteredBeforeHook);
    }

    [Theory]
    [InlineData(0x11)]
    [InlineData(0xA3)]
    public async Task Conventional_extended_right_control_aliases_publish_only_after_watchdog_evidence(int vk)
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(vk, 0x1D, up: false, extended: true));
        Assert.Empty(fixture.Presses);

        fixture.Native.SelectedSample = unchecked((short)0x8000);
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Presses.Count == 1);

        Assert.True(fixture.Presses[0].IsActive);
        Assert.Equal(fixture.Admission.Generation, fixture.Presses[0].AdmissionGeneration);
    }

    [Fact]
    public async Task Pending_press_rejects_an_admission_generation_that_was_stale_before_delivery()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Admission = new(42, false);
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1);

        Assert.Empty(fixture.Presses);
        Assert.False(fixture.Ends[0].IsActive);
    }

    [Fact]
    public async Task Accepted_press_survives_its_own_admission_change_and_racing_owner_confirmation()
    {
        await using var fixture = await Fixture.ReadyAsync(autoDispatch: false);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        fixture.OnPress = receipt =>
        {
            fixture.Presses.Add(receipt);
            fixture.Admission = new(42, false);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(2)));
            return true;
        };
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Dispatcher.PendingCount == 1);
        Exception? workerFailure = null;
        var worker = new Thread(() =>
        {
            try { fixture.Dispatcher.RunAll(); }
            catch (Exception exception) { workerFailure = exception; }
        }) { IsBackground = true };
        worker.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            fixture.Watchdog.Tick();
            await fixture.Native.BarrierAsync();
            Assert.True(fixture.Adapter.CurrentReceipt!.IsActive);
        }
        finally
        {
            release.Set();
            Assert.True(worker.Join(TimeSpan.FromSeconds(2)));
        }
        Assert.Null(workerFailure);
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Active);

        fixture.Watchdog.Tick();
        await fixture.Native.BarrierAsync();
        Assert.True(fixture.Adapter.CurrentReceipt!.IsActive);
        Assert.Single(fixture.Presses);

        fixture.Dispatcher.AutoRun = true;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => !fixture.Adapter.HasRetainedReceipt);
    }

    [Fact]
    public async Task Left_control_and_AltGr_are_blockers_and_never_selected()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0x11, 0x1D, up: false, extended: false));
        await fixture.Native.SendKeyAsync(Key(0xA5, 0x38, up: false, extended: true, system: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        await fixture.Native.BarrierAsync();

        Assert.Empty(fixture.Presses);
    }

    [Theory]
    [InlineData(0x10, 0x2A, false)]
    [InlineData(0x10, 0x36, false)]
    [InlineData(0x12, 0x38, false)]
    [InlineData(0x12, 0x38, true)]
    public async Task Normalized_shift_and_alt_sides_block_a_selected_press(int vk, int scan, bool extended)
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(vk, scan, up: false, extended: extended));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        Assert.Empty(fixture.Presses);
    }

    [Theory]
    [InlineData(0xA3, 0x1D, false)]
    [InlineData(0xA2, 0x1D, true)]
    [InlineData(0xA3, 0x00, true)]
    [InlineData(0xA3, 0x11D, true)]
    public async Task Conflicting_or_invalid_control_fingerprints_fail_closed(int vk, int scan, bool extended)
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(vk, scan, up: false, extended: extended));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Unavailable);
        Assert.Empty(fixture.Presses);
    }

    [Fact]
    public async Task Injected_events_and_same_slot_different_fingerprints_revoke_evidence()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0x41, 0x1E, up: false, injected: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        Assert.Empty(fixture.Presses);

        await fixture.RestartAndArmAsync();
        await fixture.Native.SendKeyAsync(Key(0x41, 0x1E, up: false));
        await fixture.Native.SendKeyAsync(Key(0x41, 0x30, up: false));
        Assert.Equal(RightCtrlInputStatus.Unavailable, fixture.Adapter.Status);
    }

    [Theory]
    [InlineData(0x10u, 0x80u)]
    [InlineData(0x10u, 0x10u)]
    [InlineData(0x10u, 0x04u)]
    [InlineData(0x01u, 0x00u)]
    public async Task Injected_selected_reserved_flags_up_mismatch_and_mouse_aliases_fail_closed(uint vk, uint flags)
    {
        await using var fixture = await Fixture.ReadyAsync();
        var scan = vk == 0x01 ? 0x1Eu : 0x1Du;
        var input = new RightCtrlNativeKeyboardEvent(vk == 0x10 ? 0xA3u : vk, scan, flags, 0x0100);
        await fixture.Native.SendKeyAsync(input);
        Assert.Equal(RightCtrlInputStatus.Unavailable, fixture.Adapter.Status);
    }

    [Fact]
    public async Task Negative_hook_code_never_reads_event_and_forwards_once()
    {
        await using var fixture = new Fixture();
        await fixture.Adapter.PrepareAsync();
        fixture.Native.NextResult = (nint)73;

        var result = fixture.Native.InvokeHook(-1, (nint)0x100, (nint)55);

        Assert.Equal((nint)73, result);
        Assert.Equal(0, fixture.Native.ReadCalls);
        Assert.Equal(1, fixture.Native.ForwardCalls);
    }

    [Fact]
    public async Task Callback_exception_revokes_before_forward_and_forward_failure_is_coarse_unavailable()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.ThrowOnRead = true;
        fixture.Native.ThrowOnForward = true;
        fixture.Native.ForwardCalls = 0;

        Assert.Equal(0, fixture.Native.InvokeHook(0, (nint)0x100, (nint)55));
        Assert.Equal(RightCtrlInputStatus.Unavailable, fixture.Adapter.Status);
        Assert.Equal(1, fixture.Native.ForwardCalls);
    }

    [Fact]
    public async Task Seed_requires_two_identical_all_up_samples_and_no_transition_race()
    {
        await using var fixture = new Fixture();
        fixture.Native.Seeds.Enqueue(new NativeKeyboardSample(true, new KeyOccupancy()));
        fixture.Native.Seeds.Enqueue(new NativeKeyboardSample(true, new KeyOccupancy(0x41)));
        await fixture.Adapter.PrepareAsync();
        fixture.Adapter.Activate();

        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Unavailable);

        Assert.Empty(fixture.Presses);
    }

    [Fact]
    public async Task A_later_actual_release_can_retry_a_rejected_seed_without_reactivation()
    {
        await using var fixture = new Fixture();
        fixture.Native.Seeds.Enqueue(new NativeKeyboardSample(true, new KeyOccupancy()));
        fixture.Native.Seeds.Enqueue(new NativeKeyboardSample(true, new KeyOccupancy(0x41)));
        await fixture.Adapter.PrepareAsync();
        fixture.Adapter.Activate();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Unavailable);

        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
    }

    [Fact]
    public async Task Posted_seed_commit_barrier_rejects_a_transition_queued_after_sweeps()
    {
        await using var fixture = new Fixture();
        fixture.Native.KeyAfterSecondSeed = Key(0x41, 0x1E, up: false);
        await fixture.Adapter.PrepareAsync();
        fixture.Adapter.Activate();

        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Unavailable);

        Assert.Empty(fixture.Presses);
    }

    [Fact]
    public async Task Activation_preserves_a_key_seen_down_during_preparation_until_its_actual_release()
    {
        await using var fixture = new Fixture();
        Assert.Equal(RightCtrlPrepareResult.Prepared, await fixture.Adapter.PrepareAsync());
        await fixture.Native.SendKeyAsync(Key(0x41, 0x1E, up: false));

        fixture.Adapter.Activate();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Unavailable);

        await fixture.Native.SendKeyAsync(Key(0x41, 0x1E, up: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
    }

    [Fact]
    public async Task Desktop_uncertainty_and_zero_selected_watchdog_sample_cancel_pending_press()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = 0;
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1);

        Assert.Empty(fixture.Presses);
        Assert.False(fixture.Ends[0].IsActive);
        Assert.Equal(RightCtrlCancelReason.EvidenceLost, End(fixture.Ends[0]).Reason);
    }

    [Fact]
    public async Task Input_desktop_uncertainty_rejects_arming_and_revokes_a_pending_receipt()
    {
        await using var fixture = new Fixture();
        await fixture.Adapter.PrepareAsync();
        fixture.Adapter.Activate();
        fixture.Native.DesktopState = NativeTriState.Unknown;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Unavailable);

        fixture.Native.DesktopState = NativeTriState.Yes;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.DesktopState = NativeTriState.No;
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1);
        Assert.Equal(RightCtrlCancelReason.EvidenceLost, End(fixture.Ends[0]).Reason);
    }

    [Fact]
    public async Task Terminal_before_press_is_delivered_before_any_press_and_ack_clears_exact_slot()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Ends.Count == 1);

        Assert.Empty(fixture.Presses);
        Assert.Equal(RightCtrlHoldEndKind.Released, End(fixture.Ends[0]).Kind);
        await fixture.Native.BarrierAsync();
        Assert.False(fixture.Adapter.HasRetainedReceipt);
    }

    [Fact]
    public async Task Unacknowledged_terminal_blocks_a_rapid_second_stroke_until_its_up()
    {
        await using var fixture = await Fixture.ReadyAsync(autoDispatch: false);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Dispatcher.RunAll();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await fixture.Native.BarrierAsync();

        Assert.Empty(fixture.Presses);
        Assert.Single(fixture.Ends);
    }

    [Fact]
    public async Task Dispatcher_loss_revokes_and_watchdog_retries_terminal_delivery()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Dispatcher.FailNext = true;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        fixture.Watchdog.Tick();
        await fixture.Native.BarrierAsync();
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1);

        Assert.Empty(fixture.Presses);
        Assert.Single(fixture.Errors);
    }

    [Fact]
    public async Task Recoverable_delivery_fault_can_rearm_only_after_terminal_ack_and_fresh_evidence()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Dispatcher.FailNext = true;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        await fixture.Native.BarrierAsync();
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1 && !fixture.Adapter.HasRetainedReceipt);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));

        fixture.Adapter.Activate();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);

        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Presses.Count == 1);
    }

    [Fact]
    public async Task Fault_racing_a_recovery_seed_is_not_cleared_by_that_seed_commit()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.ThrowOnSampleKey = true;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        fixture.Native.ThrowOnSampleKey = false;
        await fixture.Native.BarrierAsync();
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1 && !fixture.Adapter.HasRetainedReceipt);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));

        fixture.Native.KeyAfterSecondSeed = Key(0xA3, 0x1D, up: false, extended: true, injected: true);
        fixture.Adapter.Activate();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await fixture.Native.BarrierAsync();
        await EventuallyAsync(() => fixture.Adapter.Status != RightCtrlInputStatus.Arming);

        Assert.Equal(RightCtrlInputStatus.Unavailable, fixture.Adapter.Status);
        Assert.Empty(fixture.Presses);
    }

    [Theory]
    [InlineData(false, 0, RightCtrlCancelReason.EvidenceLost)]
    [InlineData(true, 1_800_000, RightCtrlCancelReason.Deadline)]
    [InlineData(true, -1, RightCtrlCancelReason.EvidenceLost)]
    public async Task Watchdog_source_time_and_deadline_failures_revoke_before_UI(bool selectedDown, long nextTime, RightCtrlCancelReason reason)
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Clock.Value = 0;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = selectedDown ? unchecked((short)0x8000) : (short)0;
        fixture.Clock.Value = nextTime;
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1);

        Assert.Equal(reason, End(fixture.Ends[0]).Reason);
        Assert.Empty(fixture.Presses);
    }

    [Fact]
    public async Task Missing_owner_progress_on_next_tick_revokes_receipt()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.PauseDispatch = true;
        fixture.Watchdog.Tick();
        fixture.Watchdog.Tick();
        fixture.Dispatcher.RunAll();
        Assert.False(fixture.Adapter.CurrentReceipt!.IsActive);
    }

    [Fact]
    public async Task Watchdog_native_sample_exception_revokes_without_escaping()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.ThrowOnSampleKey = true;
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Ends.Count == 1);
        Assert.Equal(RightCtrlCancelReason.EvidenceLost, End(fixture.Ends[0]).Reason);
    }

    [Theory]
    [InlineData(0x02B1u, 0x7)]
    [InlineData(0x02B1u, 0x8)]
    [InlineData(0x0218u, 0x4)]
    [InlineData(0x0218u, 0x7)]
    public async Task Session_and_power_boundaries_advance_epoch_and_require_rearming(uint message, int value)
    {
        await using var fixture = await Fixture.ReadyAsync();
        var before = fixture.Adapter.SourceEpoch;
        await fixture.Native.SendWindowMessageAsync(message, (nint)value);

        Assert.True(fixture.Adapter.SourceEpoch > before);
        Assert.NotEqual(RightCtrlInputStatus.Ready, fixture.Adapter.Status);
    }

    [Fact]
    public async Task Console_disconnect_then_reconnect_requires_fresh_arm_and_allows_a_new_hold()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendWindowMessageAsync(0x02B1, (nint)0x2);
        Assert.Equal(RightCtrlInputStatus.Unavailable, fixture.Adapter.Status);

        await fixture.Native.SendWindowMessageAsync(0x02B1, (nint)0x1);
        Assert.Equal(RightCtrlInputStatus.Arming, fixture.Adapter.Status);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Presses.Count == 1);
    }

    [Theory]
    [InlineData(NativeFailurePoint.CreateWindow)]
    [InlineData(NativeFailurePoint.RegisterSession)]
    [InlineData(NativeFailurePoint.GetDesktop)]
    [InlineData(NativeFailurePoint.InstallHook)]
    public async Task Partial_start_failure_cleans_owned_resources_in_reverse_order(NativeFailurePoint point)
    {
        await using var fixture = new Fixture();
        fixture.Native.FailAt = point;

        Assert.Equal(RightCtrlPrepareResult.Unavailable, await fixture.Adapter.PrepareAsync());
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(fixture.Native.CleanupIsReverseOfAcquisition());
        Assert.True(fixture.Ownership.Released);
    }

    [Fact]
    public async Task GetMessage_error_makes_source_unavailable_and_cleans_up()
    {
        await using var fixture = new Fixture();
        fixture.Native.NextGetMessageIsError = true;
        await fixture.Adapter.PrepareAsync();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(RightCtrlInputStatus.Unavailable, fixture.Adapter.Status);
        Assert.True(fixture.Native.UnhookCalls > 0);
    }

    [Fact]
    public async Task Unexpected_GetMessage_quit_still_cleans_every_owned_resource()
    {
        await using var fixture = new Fixture();
        fixture.Native.NextGetMessageIsQuit = true;
        await fixture.Adapter.PrepareAsync();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(fixture.Native.UnhookCalls > 0);
        Assert.True(fixture.Ownership.Released);
        Assert.False(fixture.Adapter.CallbackRootsRetained);
    }

    [Fact]
    public async Task Fatal_message_source_loss_keeps_completion_pending_until_terminal_ack()
    {
        await using var fixture = await Fixture.ReadyAsync(autoDispatch: false);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.NextGetMessageIsError = true;
        fixture.Native.Wake();
        await EventuallyAsync(() => fixture.Adapter.Completion.IsCompleted ||
            fixture.Adapter.Status == RightCtrlInputStatus.CleanupPending);

        Assert.False(fixture.Adapter.Completion.IsCompleted);
        Assert.True(fixture.Adapter.HasRetainedReceipt);
        fixture.Dispatcher.RunAll();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(fixture.Adapter.HasRetainedReceipt);
    }

    [Fact]
    public async Task Stop_revokes_immediately_and_reports_pending_without_completing_actual_cleanup()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.FailUnhook = true;
        fixture.Timeout.Release();

        var result = await fixture.Adapter.StopAsync();

        Assert.Equal(RightCtrlStopResult.CleanupPending, result);
        Assert.False(fixture.Adapter.Completion.IsCompleted);
        Assert.True(fixture.Ownership.IsHeld);

        fixture.Native.FailUnhook = false;
        fixture.Adapter.RetryCleanup();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(fixture.Ownership.Released);
    }

    [Fact]
    public async Task Actual_completion_waits_for_terminal_UI_consumption_and_exact_ack()
    {
        await using var fixture = await Fixture.ReadyAsync(autoDispatch: false);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        fixture.Watchdog.Tick();
        await fixture.Native.BarrierAsync();
        fixture.Timeout.Release();

        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());
        Assert.False(fixture.Adapter.Completion.IsCompleted);
        Assert.True(fixture.Adapter.HasRetainedReceipt);

        fixture.Dispatcher.RunAll();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(fixture.Adapter.HasRetainedReceipt);
    }

    [Fact]
    public async Task Deactivate_during_prepare_prevents_late_readiness()
    {
        await using var fixture = new Fixture();
        fixture.Native.HoldBeforeHook = true;
        var prepare = fixture.Adapter.PrepareAsync();
        await fixture.Native.BeforeHook.Task.WaitAsync(TimeSpan.FromSeconds(2));

        fixture.Adapter.Deactivate();
        fixture.Native.ContinueHook.SetResult();
        await prepare;

        Assert.NotEqual(RightCtrlInputStatus.Ready, fixture.Adapter.Status);
    }

    [Fact]
    public async Task Stop_during_prepare_times_out_inert_then_late_owner_cleans_without_readiness()
    {
        await using var fixture = new Fixture();
        fixture.Native.HoldBeforeHook = true;
        var prepare = fixture.Adapter.PrepareAsync();
        await fixture.Native.BeforeHook.Task.WaitAsync(TimeSpan.FromSeconds(2));
        fixture.Timeout.Release();

        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());
        fixture.Native.ContinueHook.SetResult();
        Assert.Equal(RightCtrlPrepareResult.Unavailable, await prepare);
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotEqual(RightCtrlInputStatus.Ready, fixture.Adapter.Status);
    }

    [Fact]
    public async Task Prepare_timeout_alone_invalidates_late_startup_before_watchdog_start()
    {
        await using var fixture = new Fixture();
        fixture.Native.HoldBeforeHook = true;
        var prepare = fixture.Adapter.PrepareAsync();
        await fixture.Native.BeforeHook.Task.WaitAsync(TimeSpan.FromSeconds(2));

        fixture.Timeout.Release();
        Assert.Equal(RightCtrlPrepareResult.Unavailable, await prepare);
        fixture.Native.ContinueHook.TrySetResult();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, fixture.Watchdog.StartCalls);
        Assert.NotEqual(RightCtrlInputStatus.Ready, fixture.Adapter.Status);
    }

    [Fact]
    public async Task Coalesced_control_wake_stays_bounded_while_owner_is_stalled_and_loses_no_activation()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.PauseDispatch = true;
        fixture.Adapter.Deactivate();
        await fixture.Native.DispatchPaused.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (var index = 0; index < 100; index++)
        {
            fixture.Adapter.Activate();
            fixture.Adapter.Deactivate();
        }
        fixture.Adapter.Activate();

        Assert.InRange(fixture.Native.PendingControlCount, 0, 1);
        fixture.Native.PauseDispatch = false;
        await fixture.Native.BarrierAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
    }

    [Fact]
    public async Task Failed_control_post_does_bounded_callback_work_and_a_later_success_delivers_pending_commands()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Adapter.Activate();
        await fixture.Native.BarrierAsync();
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Arming);
        var epochBeforePendingActivation = fixture.Adapter.SourceEpoch;
        var callsBeforeFailure = fixture.Native.PostControlCalls;
        fixture.Native.ScriptedConcurrentFailedPosts = 4;
        fixture.Native.DuringFailedPost = fixture.Adapter.Activate;
        fixture.Native.ForwardCalls = 0;

        _ = fixture.Native.InvokeKey(Key(0xA3, 0x1D, up: true, extended: true));

        Assert.Equal(1, fixture.Native.ForwardCalls);
        Assert.Equal(1, fixture.Native.PostControlCalls - callsBeforeFailure);
        Assert.InRange(fixture.Native.MaxEnsureControlWakeFrames, 0, 1);

        for (var attempt = 0; attempt < 4; attempt++) fixture.Adapter.Activate();
        await fixture.Native.BarrierAsync();
        await EventuallyAsync(() => fixture.Adapter.SourceEpoch > epochBeforePendingActivation);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
    }

    [Fact]
    public async Task Ready_fixture_failure_releases_ownership_and_completes_cleanup()
    {
        Fixture? captured = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Fixture.ReadyAsync(configure: fixture =>
        {
            captured = fixture;
            fixture.Native.FailAt = NativeFailurePoint.CreateWindow;
        }));

        Assert.NotNull(captured);
        Assert.True(captured.Ownership.Released);
        Assert.True(captured.Adapter.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Owner_join_stall_is_pending_without_thread_kill_then_completes()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.PauseDispatch = true;
        fixture.Timeout.Release();

        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());
        Assert.False(fixture.Adapter.Completion.IsCompleted);
        Assert.True(fixture.Adapter.CallbackRootsRetained);

        fixture.Native.PauseDispatch = false;
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Failed_cleanup_retains_roots_and_guard_until_retry_succeeds()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.FailDestroyWindow = true;
        fixture.Timeout.Release();
        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());

        var blocked = fixture.CreatePeer();
        Assert.Equal(RightCtrlInputStatus.Unavailable, blocked.Status);
        Assert.True(fixture.Adapter.CallbackRootsRetained);

        fixture.Native.FailDestroyWindow = false;
        fixture.Adapter.RetryCleanup();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(fixture.Adapter.CallbackRootsRetained);
    }

    [Fact]
    public async Task Cleanup_native_exception_is_contained_with_roots_retained_until_retry()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.ThrowOnDestroyWindow = true;
        fixture.Timeout.Release();

        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());
        Assert.False(fixture.Adapter.Completion.IsCompleted);
        Assert.True(fixture.Adapter.CallbackRootsRetained);

        fixture.Native.ThrowOnDestroyWindow = false;
        fixture.Adapter.RetryCleanup();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(CleanupFailure.UnregisterSession)]
    [InlineData(CleanupFailure.DestroyWindow)]
    [InlineData(CleanupFailure.UnregisterClass)]
    [InlineData(CleanupFailure.WatchdogDrain)]
    public async Task Every_owned_cleanup_stage_is_retryable_without_replacement(CleanupFailure failure)
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.FailUnregisterSession = failure == CleanupFailure.UnregisterSession;
        fixture.Native.FailDestroyWindow = failure == CleanupFailure.DestroyWindow;
        fixture.Native.FailUnregisterClass = failure == CleanupFailure.UnregisterClass;
        fixture.Watchdog.FailDrain = failure == CleanupFailure.WatchdogDrain;
        fixture.Timeout.Release();

        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());
        Assert.False(fixture.Adapter.Completion.IsCompleted);
        Assert.True(fixture.Adapter.CallbackRootsRetained);
        Assert.True(fixture.Ownership.IsHeld);

        fixture.Native.FailUnregisterSession = false;
        fixture.Native.FailDestroyWindow = false;
        fixture.Native.FailUnregisterClass = false;
        fixture.Watchdog.FailDrain = false;
        fixture.Adapter.RetryCleanup();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(fixture.Ownership.Released);
    }

    [Fact]
    public async Task Failed_control_post_and_owner_join_timeout_remain_pending_then_retry()
    {
        await using var fixture = await Fixture.ReadyAsync();
        fixture.Native.FailPostCount = 1;
        fixture.Timeout.Release();
        Assert.Equal(RightCtrlStopResult.CleanupPending, await fixture.Adapter.StopAsync());
        Assert.False(fixture.Adapter.Completion.IsCompleted);

        fixture.Adapter.RetryCleanup();
        await fixture.Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Inert_never_prepared_instance_stops_without_starting_native_work()
    {
        await using var fixture = new Fixture();
        Assert.Equal(RightCtrlStopResult.Stopped, await fixture.Adapter.StopAsync());
        Assert.True(fixture.Adapter.Completion.IsCompletedSuccessfully);
        Assert.Equal(0, fixture.Native.CreateCalls);
    }

    [Fact]
    public async Task Pause_before_prepare_is_inert_and_resume_requires_a_new_release_witness()
    {
        await using var fixture = new Fixture();
        fixture.Adapter.SetStartsPaused(true);
        Assert.Equal(0, fixture.Native.CreateCalls);
        await fixture.Adapter.PrepareAsync();
        fixture.Adapter.Activate();
        // No arming witness exemption exists while paused: use a physical pair.
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.ObservationOnly);
        Assert.Empty(fixture.Presses);
        fixture.Adapter.SetStartsPaused(false);
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Arming);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        Assert.Empty(fixture.Presses);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
        Assert.Empty(fixture.Errors);
    }

    [Fact]
    public async Task Pause_resume_preserves_delivered_hold_epoch_until_matching_release_and_ack()
    {
        await using var fixture = await Fixture.ReadyAsync();
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        fixture.Native.SelectedSample = unchecked((short)0x8000);
        fixture.Watchdog.Tick();
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Active);
        var receipt = Assert.Single(fixture.Presses);
        var epoch = fixture.Adapter.SourceEpoch;
        fixture.Adapter.SetStartsPaused(true);
        fixture.Adapter.SetStartsPaused(false);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        Assert.True(receipt.IsActive);
        Assert.Equal(epoch, fixture.Adapter.SourceEpoch);
        fixture.Native.SelectedSample = 0;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Ends.Count == 1 && !fixture.Adapter.HasRetainedReceipt &&
            fixture.Adapter.Status == RightCtrlInputStatus.Arming);
        Assert.Same(receipt, fixture.Ends[0]);
        Assert.Equal(RightCtrlHoldEndKind.Released, End(receipt).Kind);
        Assert.True(fixture.Adapter.SourceEpoch > epoch);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
        Assert.Single(fixture.Presses);
        Assert.Empty(fixture.Errors);
    }

    [Fact]
    public async Task Coalesced_pause_resume_cancels_undelivered_receipt_without_input_fault()
    {
        await using var fixture = await Fixture.ReadyAsync(autoDispatch: false);
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: false, extended: true));
        var receipt = fixture.Adapter.CurrentReceipt;
        Assert.NotNull(receipt);
        fixture.Native.PauseDispatch = true;
        fixture.Adapter.SetStartsPaused(true);
        fixture.Adapter.SetStartsPaused(false);
        fixture.Native.PauseDispatch = false;
        await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
        await EventuallyAsync(() => !receipt.IsActive);
        fixture.Dispatcher.RunAll();
        await EventuallyAsync(() => !fixture.Adapter.HasRetainedReceipt);
        Assert.Empty(fixture.Presses);
        Assert.Empty(fixture.Errors);
        Assert.Equal(RightCtrlCancelReason.Disabled, End(receipt).Reason);
    }

    private static RightCtrlNativeKeyboardEvent Key(int vk, int scan, bool up, bool extended = false,
        bool injected = false, bool system = false)
    {
        uint flags = (extended ? 0x01u : 0) | (injected ? 0x10u : 0) | (up ? 0x80u : 0);
        uint message = up ? (system ? 0x105u : 0x101u) : (system ? 0x104u : 0x100u);
        return new((uint)vk, (uint)scan, flags, message);
    }

    private static RightCtrlHoldEnd End(RightCtrlHoldReceipt receipt)
    {
        Assert.True(receipt.TryPeekEnd(out var end));
        return end;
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

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly FakeNative Native = new();
        internal readonly FakeWatchdog Watchdog = new();
        internal readonly FakeDispatcher Dispatcher = new();
        internal readonly FakeClock Clock = new();
        internal readonly FakeOwnership Ownership = new();
        internal readonly FakeTimeout Timeout = new();
        internal readonly List<RightCtrlHoldReceipt> Presses = [];
        internal readonly List<RightCtrlHoldReceipt> Ends = [];
        internal readonly List<string> Errors = [];
        internal ExternalHoldAdmissionSnapshot Admission = new(41, true);
        internal Func<RightCtrlHoldReceipt, bool>? OnPress;
        internal readonly RightCtrlInputAdapter Adapter;

        private readonly Action? _statusChanged;
        internal Fixture(Action? statusChanged = null)
        {
            _statusChanged = statusChanged;
            Adapter = CreateAdapter();
        }

        internal static async Task<Fixture> ReadyAsync(bool autoDispatch = true, Action<Fixture>? configure = null)
        {
            var fixture = new Fixture();
            fixture.Dispatcher.AutoRun = autoDispatch;
            try
            {
                configure?.Invoke(fixture);
                if (await fixture.Adapter.PrepareAsync() != RightCtrlPrepareResult.Prepared)
                    throw new InvalidOperationException("Fixture adapter did not prepare.");
                fixture.Adapter.Activate();
                await fixture.Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
                await EventuallyAsync(() => fixture.Adapter.Status == RightCtrlInputStatus.Ready);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        internal RightCtrlInputAdapter CreatePeer() => CreateAdapter();

        internal async Task RestartAndArmAsync()
        {
            await Native.SendKeyAsync(Key(0x41, 0x1E, up: true));
            await Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
            Adapter.Activate();
            await Native.SendKeyAsync(Key(0xA3, 0x1D, up: true, extended: true));
            await EventuallyAsync(() => Adapter.Status == RightCtrlInputStatus.Ready);
        }

        private RightCtrlInputAdapter CreateAdapter() => new(
            Native, Watchdog, Dispatcher, Clock.Read, () => Admission,
            receipt => OnPress?.Invoke(receipt) ?? DefaultPress(receipt),
            receipt => { Ends.Add(receipt); return receipt.TryConsumeEnd(out _); },
            Errors.Add, Ownership, Timeout.WaitAsync, _statusChanged);

        private bool DefaultPress(RightCtrlHoldReceipt receipt)
        {
            Presses.Add(receipt);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            Native.ResetForCleanup();
            Watchdog.FailDrain = false;
            Dispatcher.FailNext = false;
            Dispatcher.AutoRun = true;
            Dispatcher.RunAll();
            Native.PauseDispatch = false;
            Timeout.Release();
            Adapter.RetryCleanup();
            _ = await Adapter.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Dispatcher.RunAll();
            Adapter.RetryCleanup();
            await Adapter.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            Dispatcher.RunAll();
            Native.DrainMailbox();
        }
    }

    private sealed class FakeClock { internal long Value; internal long Read() => Value; }

    private sealed class FakeTimeout
    {
        private TaskCompletionSource _source = NewSource();
        internal Task WaitAsync(TimeSpan _) => _source.Task;
        internal void Release() => _source.TrySetResult();
        private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeWatchdog : IRightCtrlWatchdog
    {
        private Action? _tick;
        internal Action? CurrentTick => _tick;
        internal bool Armed => _tick is not null;
        internal bool FailDrain;
        internal int StartCalls;
        internal void Tick() => _tick?.Invoke();
        public void Start(TimeSpan interval, Action tick) { StartCalls++; _tick = tick; }
        public void Stop() => _tick = null;
        public bool Drain(TimeSpan timeout) => !FailDrain;
        public void Dispose() => _tick = null;
    }

    private sealed class FakeDispatcher : IHotkeyDispatcher
    {
        private readonly Queue<Action> _pending = new();
        internal bool AutoRun = true;
        internal bool FailNext;
        internal int PendingCount { get { lock (_pending) return _pending.Count; } }
        public bool TryEnqueue(Action action)
        {
            if (FailNext) { FailNext = false; return false; }
            if (AutoRun) action(); else lock (_pending) _pending.Enqueue(action);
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

    private sealed class FakeOwnership : IRightCtrlOwnership
    {
        private object? _owner;
        internal bool Released { get; private set; }
        internal bool IsHeld => _owner is not null;
        public bool TryAcquire(object owner)
        {
            if (_owner is not null) return false;
            _owner = owner;
            Released = false;
            return true;
        }
        public void Release(object owner)
        {
            if (!ReferenceEquals(_owner, owner)) return;
            _owner = null;
            Released = true;
        }
    }

    private sealed class FakeNative : IRightCtrlNative
    {
        private readonly BlockingCollection<RightCtrlNativeMessage> _messages = new();
        private RightCtrlWindowCallback? _window;
        private RightCtrlKeyboardCallback? _hook;
        private readonly ConcurrentDictionary<nint, RightCtrlNativeKeyboardEvent> _events = new();
        private readonly ConcurrentDictionary<nint, TaskCompletionSource> _barriers = new();
        private long _eventId;
        private int _order;
        private int _windowOrder;
        private int _sessionOrder;
        private int _hookOrder;
        private int _unhookOrder;
        private int _unregisterSessionOrder;
        private int _destroyOrder;
        private int _unregisterClassOrder;

        internal readonly ConcurrentQueue<NativeKeyboardSample> Seeds = new();
        internal NativeFailurePoint FailAt;
        internal bool FailUnhook;
        internal bool FailDestroyWindow;
        internal bool FailUnregisterSession;
        internal bool FailUnregisterClass;
        internal int FailPostCount;
        internal bool NextGetMessageIsError;
        internal bool NextGetMessageIsQuit;
        internal bool ThrowOnRead;
        internal bool ThrowOnForward;
        internal bool ThrowOnSampleKey;
        internal bool ThrowOnDestroyWindow;
        internal int ScriptedConcurrentFailedPosts;
        internal Action? DuringFailedPost;
        internal bool HoldBeforeHook;
        internal bool PauseDispatch;
        internal readonly TaskCompletionSource BeforeHook = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ContinueHook = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DispatchPaused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal short SelectedSample = unchecked((short)0x8000);
        internal NativeTriState DesktopState = NativeTriState.Yes;
        internal RightCtrlNativeKeyboardEvent? KeyAfterSecondSeed;
        internal nint NextResult = (nint)19;
        internal int ReadCalls;
        internal int ForwardCalls;
        internal int SeedCalls;
        internal int UnhookCalls;
        internal int CreateCalls;
        internal int PostControlCalls;
        internal int MaxEnsureControlWakeFrames;
        internal bool WindowWasTopLevelNonActivating = true;
        internal bool SessionRegisteredBeforeHook => _sessionOrder > _windowOrder && _hookOrder > _sessionOrder;
        internal int PendingControlCount => _messages.ToArray().Count(message => message.Message == RightCtrlInputAdapter.WmControl);

        public NativeCall<nint> CreateHiddenWindow(RightCtrlWindowCallback callback)
        {
            CreateCalls++;
            _window = callback;
            _windowOrder = ++_order;
            return FailAt == NativeFailurePoint.CreateWindow ? NativeCall<nint>.Failure(5) : NativeCall<nint>.Success((nint)7);
        }
        public NativeCall RegisterSessionNotifications(nint hwnd)
        {
            _sessionOrder = ++_order;
            return FailAt == NativeFailurePoint.RegisterSession ? NativeCall.Failure(6) : NativeCall.Success();
        }
        public NativeCall<nint> GetOwnerDesktop() => FailAt == NativeFailurePoint.GetDesktop ? NativeCall<nint>.Failure(7) : NativeCall<nint>.Success((nint)8);
        public NativeTriState IsInputDesktop(nint desktop) => DesktopState;
        public NativeCall<nint> InstallKeyboardHook(RightCtrlKeyboardCallback callback)
        {
            if (HoldBeforeHook)
            {
                BeforeHook.TrySetResult();
                ContinueHook.Task.GetAwaiter().GetResult();
            }
            _hook = callback;
            _hookOrder = ++_order;
            return FailAt == NativeFailurePoint.InstallHook ? NativeCall<nint>.Failure(8) : NativeCall<nint>.Success((nint)9);
        }
        public int GetMessage(out RightCtrlNativeMessage message)
        {
            if (NextGetMessageIsError) { NextGetMessageIsError = false; message = default; return -1; }
            if (NextGetMessageIsQuit) { NextGetMessageIsQuit = false; message = default; return 0; }
            message = _messages.Take();
            return message.Message == uint.MaxValue ? 0 : 1;
        }
        public void DispatchMessage(RightCtrlNativeMessage message)
        {
            while (PauseDispatch) { DispatchPaused.TrySetResult(); Thread.Yield(); }
            if (message.Message == 0x7FFF0001)
            {
                var id = message.LParam;
                try { _hook!(0, (nint)message.WParam, id); }
                finally { _events.TryRemove(id, out _); }
            }
            else if (message.Message == 0x7FFF0002)
            {
                if (_barriers.TryRemove(message.LParam, out var barrier)) barrier.TrySetResult();
            }
            else _window?.Invoke(message.Hwnd, message.Message, message.WParam, message.LParam);
        }
        public nint DefWindowProcedure(nint hwnd, uint message, nint wParam, nint lParam) => (nint)17;
        public NativeCall PostControl(nint hwnd)
        {
            PostControlCalls++;
            var ensureFrames = new StackTrace().GetFrames()?
                .Count(frame => frame.GetMethod()?.Name == "EnsureControlWake") ?? 0;
            MaxEnsureControlWakeFrames = Math.Max(MaxEnsureControlWakeFrames, ensureFrames);
            if (ScriptedConcurrentFailedPosts > 0)
            {
                ScriptedConcurrentFailedPosts--;
                DuringFailedPost?.Invoke();
                return NativeCall.Failure(11);
            }
            if (FailPostCount > 0) { FailPostCount--; return NativeCall.Failure(11); }
            _messages.Add(new(hwnd, RightCtrlInputAdapter.WmControl, 0, 0));
            return NativeCall.Success();
        }
        public void PostQuit() => _messages.Add(new(0, uint.MaxValue, 0, 0));
        public RightCtrlNativeKeyboardEvent ReadKeyboardEvent(nint pointer)
        {
            ReadCalls++;
            if (ThrowOnRead) throw new InvalidOperationException();
            return _events[pointer];
        }
        public nint CallNext(int code, nint wParam, nint lParam)
        {
            ForwardCalls++;
            if (ThrowOnForward) throw new InvalidOperationException();
            return NextResult;
        }
        public NativeCall Unhook(nint handle) { UnhookCalls++; _unhookOrder = ++_order; return FailUnhook ? NativeCall.Failure(9) : NativeCall.Success(); }
        public NativeCall UnregisterSessionNotifications(nint hwnd) { _unregisterSessionOrder = ++_order; return FailUnregisterSession ? NativeCall.Failure(12) : NativeCall.Success(); }
        public NativeCall DestroyWindow(nint hwnd)
        {
            _destroyOrder = ++_order;
            if (ThrowOnDestroyWindow) throw new InvalidOperationException();
            return FailDestroyWindow ? NativeCall.Failure(10) : NativeCall.Success();
        }
        public NativeCall UnregisterWindowClass() { _unregisterClassOrder = ++_order; return FailUnregisterClass ? NativeCall.Failure(13) : NativeCall.Success(); }
        public short SampleKey(int virtualKey)
        {
            if (ThrowOnSampleKey) throw new InvalidOperationException();
            return virtualKey is 0x11 or 0xA3 ? SelectedSample : (short)0;
        }
        public NativeKeyboardSample SampleInitialKeyboard()
        {
            SeedCalls++;
            if (SeedCalls % 2 == 0 && KeyAfterSecondSeed is { } input)
            {
                KeyAfterSecondSeed = null;
                QueueKey(input);
            }
            return Seeds.TryDequeue(out var sample) ? sample : new(true, new KeyOccupancy());
        }

        internal nint InvokeHook(int code, nint wParam, nint lParam) => _hook!(code, wParam, lParam);
        internal nint InvokeKey(RightCtrlNativeKeyboardEvent input)
        {
            var id = (nint)Interlocked.Increment(ref _eventId);
            _events[id] = input;
            try { return _hook!(0, (nint)input.Message, id); }
            finally { _events.TryRemove(id, out _); }
        }
        internal async Task SendKeyAsync(RightCtrlNativeKeyboardEvent input)
        {
            QueueKey(input);
            await BarrierAsync();
        }
        private void QueueKey(RightCtrlNativeKeyboardEvent input)
        {
            var id = (nint)Interlocked.Increment(ref _eventId);
            _events[id] = input;
            _messages.Add(new(0, 0x7FFF0001, (nint)input.Message, id));
        }
        internal async Task SendWindowMessageAsync(uint message, nint wParam)
        {
            _messages.Add(new((nint)7, message, wParam, 0));
            await BarrierAsync();
        }
        internal void Wake() => _messages.Add(new((nint)7, 0x0400, 0, 0));
        internal async Task BarrierAsync()
        {
            var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var id = (nint)Interlocked.Increment(ref _eventId);
            _barriers[id] = marker;
            _messages.Add(new(0, 0x7FFF0002, 0, id));
            await marker.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        internal bool CleanupIsReverseOfAcquisition()
        {
            var values = new[] { _unhookOrder, _unregisterSessionOrder, _destroyOrder, _unregisterClassOrder }.Where(v => v > 0).ToArray();
            return values.SequenceEqual(values.OrderBy(v => v));
        }

        internal void DrainMailbox()
        {
            while (_messages.TryTake(out var message))
            {
                if (message.Message == 0x7FFF0001) _events.TryRemove(message.LParam, out _);
                if (message.Message == 0x7FFF0002 && _barriers.TryRemove(message.LParam, out var barrier))
                    barrier.TrySetCanceled();
            }
            if (!_events.IsEmpty || !_barriers.IsEmpty)
                throw new InvalidOperationException("Fake native mailbox retained callbacks after completion.");
        }

        internal void ResetForCleanup()
        {
            FailAt = NativeFailurePoint.None;
            FailUnhook = false;
            FailDestroyWindow = false;
            FailUnregisterSession = false;
            FailUnregisterClass = false;
            FailPostCount = 0;
            NextGetMessageIsError = false;
            NextGetMessageIsQuit = false;
            ThrowOnRead = false;
            ThrowOnForward = false;
            ThrowOnSampleKey = false;
            ThrowOnDestroyWindow = false;
            ScriptedConcurrentFailedPosts = 0;
            DuringFailedPost = null;
            HoldBeforeHook = false;
            PauseDispatch = false;
            DesktopState = NativeTriState.Yes;
            SelectedSample = unchecked((short)0x8000);
            KeyAfterSecondSeed = null;
            ContinueHook.TrySetResult();
        }
    }
}

public enum NativeFailurePoint { None, CreateWindow, RegisterSession, GetDesktop, InstallHook }
public enum CleanupFailure { UnregisterSession, DestroyWindow, UnregisterClass, WatchdogDrain }
