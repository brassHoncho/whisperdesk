using System.Collections.Concurrent;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class HotkeyServiceTests
{
    [Theory]
    [InlineData(HotkeyRegistrationScope.Recording)]
    [InlineData(HotkeyRegistrationScope.Palette)]
    public void PauseAndResumeRejectQueuedStartsAndRequireHeldKeyRelease(HotkeyRegistrationScope scope)
    {
        var fixture = new Fixture(); using var service = fixture.Create(scope); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(settings)); var id = service.ActiveRegistrationId!.Value;
        fixture.Send(id, settings.Chord, 101);
        service.SetStartsPaused(true);
        fixture.Dispatcher.Drain(); Assert.Empty(fixture.Actions);
        fixture.Send(id, settings.Chord, 102); fixture.Dispatcher.Drain(); Assert.Empty(fixture.Actions);
        fixture.Native.Down.Add(settings.Chord.VirtualKey);
        service.SetStartsPaused(false);
        fixture.Send(id, settings.Chord, 103); fixture.Dispatcher.Drain(); Assert.Empty(fixture.Actions);
        Assert.True(fixture.Timer.Running);
        fixture.Native.Down.Clear(); fixture.Native.Tick = 104; fixture.Timer.Fire();
        Assert.False(fixture.Timer.Running);
        fixture.Send(id, settings.Chord, 103); fixture.Dispatcher.Drain(); Assert.Empty(fixture.Actions);
        fixture.Send(id, settings.Chord, 105); fixture.Dispatcher.Drain(); Assert.Single(fixture.Actions);
        Assert.Equal(settings, service.CurrentSettings); Assert.Single(fixture.Native.Registered);
    }

    [Theory]
    [InlineData(HotkeyRegistrationScope.Recording)]
    [InlineData(HotkeyRegistrationScope.Palette)]
    public void ShortcutCaptureReportsRegisteredChordOnceWithoutInvokingAction(HotkeyRegistrationScope scope)
    {
        var fixture = new Fixture(); using var service = fixture.Create(scope); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(settings)); service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var captured = new List<RecordingShortcutChord>();
        service.SetShortcutCapture(captured.Add);

        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();

        Assert.Equal([settings.Chord], captured);
        Assert.Empty(fixture.Actions);
    }

    [Fact]
    public void MessageQueuedBeforeCaptureCannotBeRecapturedByEditor()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(settings)); service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var captured = new List<RecordingShortcutChord>();
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1);
        service.SetShortcutCapture(captured.Add);
        fixture.Dispatcher.Drain();

        Assert.Empty(captured); Assert.Empty(fixture.Actions);
    }

    [Fact]
    public void MessageQueuedDuringCaptureCannotStartAfterEditorCloses()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(settings)); service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var captured = new List<RecordingShortcutChord>(); service.SetShortcutCapture(captured.Add);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1);
        service.SetShortcutCapture(null);
        fixture.Dispatcher.Drain();

        Assert.Empty(captured); Assert.Empty(fixture.Actions);
    }

    [Fact]
    public void ShortcutCaptureWithdrawsExternalStartAdmission()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        Assert.True(service.CaptureExternalAdmission().CanStart);
        service.SetShortcutCapture(_ => { });
        Assert.False(service.CaptureExternalAdmission().CanStart);
    }

    [Fact]
    public void EndingShortcutCaptureWhileChordIsHeldRequiresRelease()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(settings)); service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        service.SetShortcutCapture(_ => { });
        fixture.Native.Down.Add(settings.Chord.VirtualKey);
        service.SetShortcutCapture(null);

        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions); Assert.True(fixture.Timer.Running);

        fixture.Native.Down.Clear(); fixture.Native.Tick = 104; fixture.Timer.Fire();
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, 103); fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, 105); fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);
    }

    [Theory]
    [InlineData(HotkeyRegistrationScope.Recording)]
    [InlineData(HotkeyRegistrationScope.Palette)]
    public async Task SavingDifferentHeldChordRequiresReleaseBeforeFreshPress(HotkeyRegistrationScope scope)
    {
        var fixture = new Fixture(); using var service = fixture.Create(scope); Assert.True(service.Install());
        var original = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(original)); service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var changed = original with { Chord = RecordingShortcutChord.Parse("Ctrl+F8") };
        fixture.Native.Down.Add(changed.Chord.VirtualKey);

        Assert.True((await service.SaveAsync(changed, _ => Task.CompletedTask, () => false)).Saved);
        var id = service.ActiveRegistrationId!.Value;
        fixture.Send(id, changed.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions); Assert.True(fixture.Timer.Running);

        fixture.Native.Down.Clear(); fixture.Native.Tick = 104; fixture.Timer.Fire();
        fixture.Send(id, changed.Chord, 103); fixture.Dispatcher.Drain(); Assert.Empty(fixture.Actions);
        fixture.Send(id, changed.Chord, 105); fixture.Dispatcher.Drain(); Assert.Single(fixture.Actions);
    }

    [Theory]
    [InlineData(RecordingShortcutMode.Toggle)]
    [InlineData(RecordingShortcutMode.Hold)]
    public async Task BareFunctionKeySavesPersistsAndRegistersWithSelectedMode(RecordingShortcutMode mode)
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var bare = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("F9"), mode);
        RecordingShortcutSettings? persisted = null;

        var result = await service.SaveAsync(bare, settings => { persisted = settings; return Task.CompletedTask; }, () => false);

        Assert.True(result.Saved);
        Assert.Equal(bare, persisted);
        Assert.Equal(bare, service.CurrentSettings);
        Assert.Equal((0x4000u, 0x78), fixture.Native.Registered[service.ActiveRegistrationId!.Value]);
        if (mode == RecordingShortcutMode.Toggle)
        {
            fixture.Send(service.ActiveRegistrationId.Value, bare.Chord, fixture.Native.Tick + 1);
            fixture.Dispatcher.Drain();
            Assert.Equal(HotkeyActionKind.Toggle, Assert.Single(fixture.Actions).Kind);
        }
        else
        {
            fixture.Native.Down.Add(bare.Chord.VirtualKey);
            fixture.Send(service.ActiveRegistrationId.Value, bare.Chord, fixture.Native.Tick + 1);
            fixture.Dispatcher.Drain();
            Assert.Equal(HotkeyActionKind.HoldPressed, Assert.Single(fixture.Actions).Kind);
            fixture.Native.Down.Clear(); fixture.Native.Tick++; fixture.Clock += 50; fixture.Timer.Fire();
            Assert.Equal(HotkeyActionKind.HoldReleased, fixture.Actions[^1].Kind);
        }
    }

    [Fact]
    public void ShortcutCaptureRejectsCanStopAdmissionAndActiveGesture()
    {
        var canStopFixture = new Fixture(); using var canStop = canStopFixture.Create(); Assert.True(canStop.Install());
        Assert.True(canStop.Activate(RecordingShortcutSettings.Default));
        canStop.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStop);
        Assert.Throws<InvalidOperationException>(() => canStop.SetShortcutCapture(_ => { }));

        var gestureFixture = new Fixture(); using var gesture = gestureFixture.Create(); Assert.True(gesture.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(gesture.Activate(settings)); gesture.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        gestureFixture.Native.Down.UnionWith([0x11, 0x12, settings.Chord.VirtualKey]);
        gestureFixture.Send(gesture.ActiveRegistrationId!.Value, settings.Chord, gestureFixture.Native.Tick + 1);
        gestureFixture.Dispatcher.Drain();
        Assert.True(gesture.HasActiveGesture);
        Assert.Throws<InvalidOperationException>(() => gesture.SetShortcutCapture(_ => { }));
    }

    [Fact]
    public void DisposeRevokesShortcutCaptureCallback()
    {
        var fixture = new Fixture(); var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default;
        Assert.True(service.Activate(settings)); service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var captured = new List<RecordingShortcutChord>(); service.SetShortcutCapture(captured.Add);
        var id = service.ActiveRegistrationId!.Value;
        service.Dispose();

        fixture.Send(id, settings.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();
        Assert.Empty(captured); Assert.Empty(fixture.Actions); Assert.True(fixture.Native.RemoveCalled);
    }

    [Fact]
    public void PausedRecordingStillAcceptsToggleStopButPaletteNeverDoes()
    {
        foreach (var scope in new[] { HotkeyRegistrationScope.Recording, HotkeyRegistrationScope.Palette })
        {
            var fixture = new Fixture(); using var service = fixture.Create(scope); Assert.True(service.Install());
            Assert.True(service.Activate(RecordingShortcutSettings.Default));
            service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStop);
            service.SetStartsPaused(true);
            fixture.Send(service.ActiveRegistrationId!.Value, RecordingShortcutSettings.Default.Chord, 101);
            fixture.Dispatcher.Drain();
            Assert.Equal(scope == HotkeyRegistrationScope.Recording ? 1 : 0, fixture.Actions.Count);
        }
    }

    [Fact]
    public void PausedActiveHoldPreservesMatchingReleaseAndRecorderTarget()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(service.Activate(settings)); fixture.Native.Down.UnionWith([0x11, 0x12, settings.Chord.VirtualKey]);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, 101); fixture.Dispatcher.Drain();
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(service.BindRecorder(ticket, starting));
        service.SetStartsPaused(true);
        Assert.True(service.IsGestureActive(ticket)); Assert.False(service.CaptureExternalAdmission().CanStart);
        fixture.Native.Down.Clear(); fixture.Clock = 50; fixture.Timer.Fire();
        Assert.Equal(HotkeyActionKind.HoldReleased, fixture.Actions[1].Kind);
        Assert.Same(ticket, fixture.Actions[1].Ticket);
        Assert.Equal(HoldRecorderAction.Stop, service.ReleaseRecorder(ticket, starting with { State = SessionState.Recording }));
        Assert.Equal(HoldRecorderAction.None, service.ReleaseRecorder(ticket, starting with { State = SessionState.Recording }));
        Assert.False(fixture.Timer.Running);
    }

    [Fact]
    public void PauseCancelsUnadmittedDelayedHoldWithoutStartingIt()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(service.Activate(settings));
        fixture.Native.Down.UnionWith([0x11, 0x12, settings.Chord.VirtualKey]);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, 101); fixture.Dispatcher.Drain();
        fixture.Native.Down.Clear(); fixture.Clock = 50; fixture.Timer.Fire();
        fixture.Actions.Clear(); fixture.Native.Down.UnionWith([0x11, 0x12, settings.Chord.VirtualKey]); fixture.Clock = 75;
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, 102); fixture.Dispatcher.Drain();
        Assert.True(service.HasActiveGesture); Assert.Empty(fixture.Actions);
        service.SetStartsPaused(true); fixture.Clock = 100; fixture.Timer.Fire();
        Assert.Empty(fixture.Actions); Assert.False(service.HasActiveGesture); Assert.False(fixture.Timer.Running);
    }

    [Fact]
    public async Task SavingAnotherShortcutWhilePausedDoesNotResumeKeyboardStarts()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        service.SetStartsPaused(true);
        var changed = RecordingShortcutSettings.Default with { Chord = RecordingShortcutChord.Parse("Ctrl+F8") };
        Assert.True((await service.SaveAsync(changed, _ => Task.CompletedTask, () => false)).Saved);
        fixture.Send(service.ActiveRegistrationId!.Value, changed.Chord, 101); fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions); Assert.False(service.CaptureExternalAdmission().CanStart);
        service.SetStartsPaused(false);
        fixture.Send(service.ActiveRegistrationId!.Value, changed.Chord, 102); fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);
    }

    [Fact]
    public void PauseRejectsStaleExternalAdmissionAndPreservesAdmittedExternalRelease()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var stale = fixture.Receipt(service.CaptureExternalAdmission());
        service.SetStartsPaused(true); service.SetStartsPaused(false);
        Assert.False(service.TryBeginExternalHold(stale)); Assert.Empty(fixture.Actions);
        var admitted = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(admitted));
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(service.BindRecorder(ticket, starting));
        service.SetStartsPaused(true);
        Assert.True(admitted.IsActive); Assert.True(service.IsGestureActive(ticket));
        Assert.True(admitted.TryRelease());
        Assert.True(service.EndExternalHold(admitted));
        Assert.Equal(HotkeyActionKind.HoldReleased, fixture.Actions[1].Kind);
        Assert.Equal(HoldRecorderAction.Stop, service.ReleaseRecorder(ticket, starting with { State = SessionState.Recording }));
    }

    [Fact]
    public void FailedSubclassInstallationRegistersNothing()
    {
        var fixture = new Fixture(); fixture.Native.InstallSucceeds = false;
        using var service = fixture.Create();

        Assert.False(service.Install());
        Assert.False(service.Activate(RecordingShortcutSettings.Default));
        Assert.Empty(fixture.Native.Registered);
        Assert.Contains(fixture.Errors, error => error.Contains("install", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StartupConflictLeavesShortcutUnavailable()
    {
        var fixture = new Fixture(); fixture.Native.RejectRegistrations = true;
        using var service = fixture.Create(); Assert.True(service.Install());

        Assert.False(service.Activate(RecordingShortcutSettings.Default));

        Assert.Null(service.CurrentSettings);
        Assert.Single(fixture.Native.RegisterAttempts);
        Assert.Equal(0x4003u, fixture.Native.RegisterAttempts[0].Modifiers);
        Assert.Empty(fixture.Native.Registered);
    }

    [Fact]
    public async Task CandidateRegistrationAndPersistenceFailuresPreserveOldBinding()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var oldId = fixture.Native.Registered.Single().Key;
        var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);

        fixture.Native.RejectRegistrations = true;
        var conflict = await service.SaveAsync(changed, _ => Task.CompletedTask, () => false);
        Assert.False(conflict.Saved); Assert.Equal(oldId, fixture.Native.Registered.Single().Key);

        fixture.Native.RejectRegistrations = false;
        var failed = await service.SaveAsync(changed, _ => throw new IOException("private"), () => false);
        Assert.False(failed.Saved); Assert.Equal(oldId, fixture.Native.Registered.Single().Key);
        Assert.Equal(RecordingShortcutSettings.Default, service.CurrentSettings);
    }

    [Fact]
    public async Task ImportCoordinatorChangedShortcutRunsWholeCommitOnceAndPreservesDurableRejection()
    {
        foreach (var outcome in new[]
        {
            LegacyPreferencesCommitStatus.Committed,
            LegacyPreferencesCommitStatus.CommittedRefreshUnavailable,
            LegacyPreferencesCommitStatus.NotCommitted,
            LegacyPreferencesCommitStatus.OutcomeUncertain
        })
        {
            var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
            Assert.True(service.Activate(RecordingShortcutSettings.Default));
            var oldId = service.ActiveRegistrationId;
            var changed = RecordingShortcutSettings.Default with
            {
                Chord = RecordingShortcutChord.Parse("Ctrl+Right"),
                Mode = RecordingShortcutMode.Hold
            };
            var coreCalls = 0;
            var coordinator = new LegacyPreferencesImportCoordinator(
                admissionAvailable: () => true,
                drain: _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
                commit: _ =>
                {
                    coreCalls++;
                    var committed = outcome is LegacyPreferencesCommitStatus.Committed or LegacyPreferencesCommitStatus.CommittedRefreshUnavailable;
                    return Task.FromResult(new LegacyPreferenceImportResult([], [], committed, outcome));
                },
                saveShortcut: service.SaveAsync);

            var execution = await coordinator.ExecuteAsync(changed, service.CurrentSettings);

            Assert.Equal(1, coreCalls);
            Assert.Equal(outcome switch
            {
                LegacyPreferencesCommitStatus.Committed => LegacyImportExecutionStatus.Committed,
                LegacyPreferencesCommitStatus.CommittedRefreshUnavailable => LegacyImportExecutionStatus.RefreshRequired,
                LegacyPreferencesCommitStatus.OutcomeUncertain => LegacyImportExecutionStatus.OutcomeUncertain,
                _ => LegacyImportExecutionStatus.NotCommitted
            }, execution.Status);
            if (outcome is LegacyPreferencesCommitStatus.NotCommitted or LegacyPreferencesCommitStatus.OutcomeUncertain)
            {
                Assert.Equal(oldId, service.ActiveRegistrationId);
                Assert.Single(fixture.Native.Registered);
            }
            else
            {
                Assert.NotEqual(oldId, service.ActiveRegistrationId);
                Assert.Single(fixture.Native.Registered);
            }
        }
    }

    [Fact]
    public async Task ImportCoordinatorCandidateFailureDoesNotCallCoreOrDropPriorBinding()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var oldId = service.ActiveRegistrationId;
        fixture.Native.RejectRegistrations = true;
        var coreCalls = 0;
        var changed = RecordingShortcutSettings.Default with { Chord = RecordingShortcutChord.Parse("Ctrl+Right") };
        var coordinator = new LegacyPreferencesImportCoordinator(
            () => true,
            _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
            _ => { coreCalls++; return Task.FromResult(new LegacyPreferenceImportResult([], [], false)); },
            service.SaveAsync);

        var result = await coordinator.ExecuteAsync(changed, service.CurrentSettings);

        Assert.Equal(LegacyImportExecutionStatus.CandidateRejected, result.Status);
        Assert.Equal(0, coreCalls);
        Assert.Equal(oldId, service.ActiveRegistrationId);
        Assert.Single(fixture.Native.Registered);
    }

    [Fact]
    public async Task ImportCoordinatorEqualShortcutBypassesHotkeyCallbackAndCommitsOnce()
    {
        var saveCalls = 0; var coreCalls = 0;
        var current = RecordingShortcutSettings.Default;
        var coordinator = new LegacyPreferencesImportCoordinator(
            () => true,
            _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
            _ => { coreCalls++; return Task.FromResult(new LegacyPreferenceImportResult([], [], true, LegacyPreferencesCommitStatus.Committed)); },
            (_, _, _) => { saveCalls++; return Task.FromResult(new HotkeySaveResult(false, false, "must be bypassed")); });

        var result = await coordinator.ExecuteAsync(current, current);

        Assert.Equal(LegacyImportExecutionStatus.Committed, result.Status);
        Assert.Equal(1, coreCalls);
        Assert.Equal(0, saveCalls);
    }

    [Fact]
    public async Task ReplacementPersistsBeforePromotingCandidateAndRetiringOldId()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var oldId = fixture.Native.Registered.Single().Key;
        var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);

        var result = await service.SaveAsync(changed, settings =>
        {
            Assert.Equal(2, fixture.Native.Registered.Count);
            Assert.Equal(oldId, service.ActiveRegistrationId);
            Assert.Equal("Ctrl+Right", settings.Chord.Display);
            return Task.CompletedTask;
        }, () => false);

        Assert.True(result.Saved);
        Assert.Equal(changed, service.CurrentSettings);
        Assert.DoesNotContain(oldId, fixture.Native.Registered.Keys);
        Assert.Single(fixture.Native.Registered);
        Assert.True(fixture.Native.Registered.Single().Key > oldId);
    }

    [Fact]
    public async Task ModeOnlyNoOpAndDisableFollowTheirDistinctTransactions()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var id = service.ActiveRegistrationId;
        var persists = 0;

        var noOp = await service.SaveAsync(RecordingShortcutSettings.Default, _ => { persists++; return Task.CompletedTask; }, () => false);
        Assert.True(noOp.Saved); Assert.False(noOp.Changed); Assert.Equal(0, persists);

        var hold = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True((await service.SaveAsync(hold, _ => { persists++; return Task.CompletedTask; }, () => false)).Saved);
        Assert.Equal(id, service.ActiveRegistrationId); Assert.Equal(1, persists);

        var disabled = hold with { Enabled = false };
        Assert.True((await service.SaveAsync(disabled, _ =>
        {
            Assert.Contains(id!.Value, fixture.Native.Registered.Keys);
            persists++;
            return Task.CompletedTask;
        }, () => false)).Saved);
        Assert.Null(service.ActiveRegistrationId); Assert.Empty(fixture.Native.Registered); Assert.Equal(2, persists);
    }

    [Fact]
    public async Task ModeOnlySaveChangesTheBehaviorOfTheReusedRegistration()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var id = service.ActiveRegistrationId!.Value;
        var hold = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True((await service.SaveAsync(hold, _ => Task.CompletedTask, () => false)).Saved);
        fixture.Native.Down.UnionWith([0x11, 0x12, 0x20]);

        fixture.Send(id, hold.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();

        Assert.Equal(HotkeyActionKind.HoldPressed, Assert.Single(fixture.Actions).Kind);
        Assert.Equal(id, service.ActiveRegistrationId);
    }

    [Fact]
    public async Task CandidateCleanupFailureRemainsOwnedButInertUntilDisposeRetry()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        fixture.Native.UnregisterFailuresRemaining = 1;
        var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);

        var result = await service.SaveAsync(changed, _ => throw new IOException(), () => false);

        Assert.False(result.Saved);
        Assert.Equal(2, fixture.Native.Registered.Count);
        var inertId = fixture.Native.Registered.Keys.Max();
        fixture.Send(inertId, changed.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);
        service.Dispose();
        Assert.Empty(fixture.Native.Registered);
    }

    [Fact]
    public async Task CandidateMessageCreatedDuringPersistenceNeverActsAfterPromotion()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Toggle);

        var result = await service.SaveAsync(changed, _ =>
        {
            var candidate = fixture.Native.Registered.Keys.Max();
            fixture.Send(candidate, changed.Chord, fixture.Native.Tick + 1);
            return Task.CompletedTask;
        }, () => false);
        fixture.Dispatcher.Drain();

        Assert.True(result.Saved);
        Assert.Empty(fixture.Actions);
    }

    [Fact]
    public async Task FailedRetirementLeavesOldRegistrationOwnedAndInert()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var oldId = service.ActiveRegistrationId!.Value;
        fixture.Native.UnregisterFailuresRemaining = 1;
        var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Toggle);

        Assert.True((await service.SaveAsync(changed, _ => Task.CompletedTask, () => false)).Saved);
        fixture.Send(oldId, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();

        Assert.Empty(fixture.Actions);
        Assert.Equal(2, fixture.Native.Registered.Count);
    }

    [Fact]
    public void MessagesRequireActiveIdPayloadGenerationAndStrictlyNewTimestamp()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var id = service.ActiveRegistrationId!.Value;
        var cutoff = fixture.Native.Tick;

        fixture.Send(id + 1, RecordingShortcutSettings.Default.Chord, cutoff + 1);
        fixture.Send(id, RecordingShortcutChord.Parse("Ctrl+Right"), cutoff + 1);
        fixture.Send(id, RecordingShortcutSettings.Default.Chord, cutoff);
        fixture.Send(id, RecordingShortcutSettings.Default.Chord, cutoff + 1);
        service.AdvanceActionBoundary();
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);

        fixture.Send(id, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);
        Assert.Equal(HotkeyActionKind.Toggle, fixture.Actions[0].Kind);
    }

    [Fact]
    public void StartingToRecordingAdmissionDropsActionQueuedWhileStarting()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var id = service.ActiveRegistrationId!.Value;
        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
        fixture.Send(id, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick + 1);

        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStop);
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);

        fixture.Send(id, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick + 1);
        fixture.Dispatcher.Drain();
        Assert.Equal(HotkeyActionKind.Toggle, Assert.Single(fixture.Actions).Kind);
    }

    [Fact]
    public void TimestampComparisonHandlesWrapAndConservativelyDropsHalfRange()
    {
        var fixture = new Fixture { Native = { Tick = uint.MaxValue - 2 } };
        using var service = fixture.Create(); Assert.True(service.Install()); Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var id = service.ActiveRegistrationId!.Value;

        fixture.Send(id, RecordingShortcutSettings.Default.Chord, 1);
        fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);

        fixture.Actions.Clear(); fixture.Native.Tick = 100; service.AdvanceActionBoundary();
        fixture.Native.Tick = 100u + 0x80000001u;
        fixture.Send(id, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick);
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);
        fixture.Native.Tick++;
        fixture.Send(id, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick);
        fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);
    }

    [Fact]
    public void HoldSamplesOnlyConfiguredChordAtMostTwentyHertzAndReleasesOnce()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);
        Assert.True(service.Activate(settings)); var id = service.ActiveRegistrationId!.Value;
        Assert.Equal(new[] { 0x27 }, fixture.Native.KeyReads); // One activation rearm check, before timed hold sampling.
        fixture.Native.KeyReads.Clear();
        fixture.Native.Down.UnionWith([0x11, 0x27]);

        fixture.Send(id, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions); Assert.Equal(HotkeyActionKind.HoldPressed, fixture.Actions[0].Kind);
        var ticket = fixture.Actions[0].Ticket;
        fixture.Send(id, settings.Chord, fixture.Native.Tick + 2); fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);
        Assert.Equal(new[] { 0x27, 0x11 }, fixture.Native.KeyReads);

        fixture.Clock = 49; fixture.Timer.Fire(); Assert.Equal(2, fixture.Native.KeyReads.Count);
        fixture.Clock = 50; fixture.Timer.Fire(); Assert.Equal(4, fixture.Native.KeyReads.Count);
        fixture.Native.Down.Remove(0x27); fixture.Clock = 100; fixture.Timer.Fire();
        Assert.Equal(2, fixture.Actions.Count); Assert.Equal(HotkeyActionKind.HoldReleased, fixture.Actions[1].Kind);
        Assert.Same(ticket, fixture.Actions[1].Ticket); Assert.False(fixture.Timer.Running);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void MissingOrLowBitOnlyEvidenceNeverAdmitsHold(short keyState)
    {
        var fixture = new Fixture(); fixture.Native.OverrideKeyState = keyState;
        using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(service.Activate(settings));

        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();

        Assert.Empty(fixture.Actions); Assert.False(fixture.Timer.Running);
    }

    [Fact]
    public void InvalidatedHoldTicketCannotAdmitAgainButGestureStaysConsumedUntilRelease()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);
        Assert.True(service.Activate(settings)); fixture.Native.Down.UnionWith([0x11, 0x27]);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        var ticket = Assert.Single(fixture.Actions).Ticket!;

        service.InvalidateTicket(ticket);

        Assert.False(service.IsGestureActive(ticket));
        Assert.True(service.HasActiveGesture);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 2); fixture.Dispatcher.Drain();
        Assert.Single(fixture.Actions);
        fixture.Native.Down.Clear(); fixture.Clock = 50; fixture.Timer.Fire();
        Assert.False(service.HasActiveGesture);
    }

    [Fact]
    public void NewHoldInsideSamplingIntervalDefersItsInitialEvidenceCheck()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);
        Assert.True(service.Activate(settings)); fixture.Native.Down.UnionWith([0x11, 0x27]);
        var id = service.ActiveRegistrationId!.Value;
        fixture.Send(id, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        fixture.Native.Down.Clear(); fixture.Clock = 50; fixture.Timer.Fire();
        fixture.Actions.Clear(); fixture.Native.KeyReads.Clear(); fixture.Native.Down.UnionWith([0x11, 0x27]); fixture.Clock = 75;

        fixture.Send(id, settings.Chord, fixture.Native.Tick + 2); fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions); Assert.Empty(fixture.Native.KeyReads); Assert.True(fixture.Timer.Running);
        fixture.Clock = 100; fixture.Timer.Fire();
        Assert.Single(fixture.Actions); Assert.Equal(HotkeyActionKind.HoldPressed, fixture.Actions[0].Kind);
    }

    [Fact]
    public void HoldReceiptMatchesRecorderIdsAndChoosesStartingCancelOrRecordingStop()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(service.Activate(settings)); fixture.Native.Down.UnionWith([0x11, 0x12, 0x20]);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var recordingId = Guid.NewGuid(); var attemptId = Guid.NewGuid();
        var starting = new RecorderSnapshot(recordingId, attemptId, SessionState.Starting, 1);

        Assert.True(service.BindRecorder(ticket, starting));
        Assert.Equal(HoldRecorderAction.None, service.ReleaseRecorder(ticket,
            new(Guid.NewGuid(), attemptId, SessionState.Starting, 2)));
        Assert.True(service.BindRecorder(ticket, starting));
        Assert.Equal(HoldRecorderAction.Cancel, service.ReleaseRecorder(ticket, starting));
        Assert.True(service.BindRecorder(ticket, starting));
        Assert.Equal(HoldRecorderAction.Stop, service.ReleaseRecorder(ticket, starting with { State = SessionState.Recording }));
    }

    [Fact]
    public void ReleaseDuringProviderPreparationCannotBindOrTouchNewerRecording()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(service.Activate(settings)); fixture.Native.Down.UnionWith([0x11, 0x12, 0x20]);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        fixture.Native.Down.Clear(); fixture.Clock = 50; fixture.Timer.Fire();
        var newer = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Recording, 1);

        Assert.False(service.BindRecorder(ticket, newer with { State = SessionState.Starting }));
        Assert.Equal(HoldRecorderAction.None, service.ReleaseRecorder(ticket, newer));
    }

    [Fact]
    public void UiDetachAndFailureReadyTransitionsRemoveHoldRecorderTarget()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(service.Activate(settings)); fixture.Native.Down.UnionWith([0x11, 0x12, 0x20]);
        fixture.Send(service.ActiveRegistrationId!.Value, settings.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);

        Assert.True(service.BindRecorder(ticket, starting));
        Assert.True(service.RefreshRecorderTarget(starting with { State = SessionState.Error }));
        Assert.Equal(HoldRecorderAction.None, service.ReleaseRecorder(ticket, starting));
        Assert.True(service.BindRecorder(ticket, starting));
        service.InvalidateTicket(ticket);
        Assert.Equal(HoldRecorderAction.None, service.ReleaseRecorder(ticket, starting with { State = SessionState.Recording }));
    }

    [Fact]
    public async Task TerminalSaveCannotReactivateAndDisposeOrdersInertnessBeforeNativeCleanup()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install()); Assert.True(service.Activate(RecordingShortcutSettings.Default));
        var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Toggle);
        var terminal = false;
        var result = await service.SaveAsync(changed, _ => { terminal = true; return Task.CompletedTask; }, () => terminal);
        Assert.True(result.Saved); Assert.Null(service.ActiveRegistrationId);

        service.Dispose();
        Assert.True(fixture.Native.RemoveCalled);
        Assert.Empty(fixture.Native.Registered);
        Assert.False(fixture.Timer.Running);
    }

    [Fact]
    public void DisposeDuringPendingSaveCommitsPreferenceWithoutReactivatingRegistration()
    {
        UiThreadPump.Run(async () =>
        {
            var fixture = new Fixture(); var service = fixture.Create(); Assert.True(service.Install());
            Assert.True(service.Activate(RecordingShortcutSettings.Default));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var changed = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);
            var save = service.SaveAsync(changed, async _ => { entered.TrySetResult(); await release.Task; }, () => false);
            await entered.Task;

            service.Dispose();
            release.TrySetResult();
            var result = await save;

            Assert.True(result.Saved);
            Assert.Equal(changed, service.CurrentSettings);
            Assert.Null(service.ActiveRegistrationId);
            Assert.Empty(fixture.Native.Registered);
        });
    }

    [Fact]
    public void CallbackExceptionsAreContainedAndOwnedMessagesConsumed()
    {
        var fixture = new Fixture(); fixture.Dispatcher.Throw = true;
        using var service = fixture.Create(); Assert.True(service.Install()); Assert.True(service.Activate(RecordingShortcutSettings.Default));

        var result = fixture.Send(service.ActiveRegistrationId!.Value, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick + 1);

        Assert.Equal(0, result); Assert.Empty(fixture.Errors);
    }

    [Fact]
    public void CallbackFailureReportsOnlyAfterUiDispatch()
    {
        var fixture = new Fixture(); fixture.Native.ThrowOnMessageTime = true;
        using var service = fixture.Create(); Assert.True(service.Install()); Assert.True(service.Activate(RecordingShortcutSettings.Default));

        var result = fixture.Send(service.ActiveRegistrationId!.Value, RecordingShortcutSettings.Default.Chord, fixture.Native.Tick + 1);

        Assert.Equal(0, result);
        Assert.Empty(fixture.Errors);
        fixture.Dispatcher.Drain();
        Assert.Single(fixture.Errors);
    }

    [Fact]
    public void RemovalFailureKeepsDormantCallbackUntilNcDestroyIsForwarded()
    {
        var fixture = new Fixture(); fixture.Native.RemoveSucceeds = false;
        var service = fixture.Create(); Assert.True(service.Install()); Assert.True(service.Activate(RecordingShortcutSettings.Default));
        service.Dispose();

        var forwarded = fixture.Native.Callback!(123, HotkeyService.WmNcDestroy, 0, 0);

        Assert.Equal(77, forwarded);
        Assert.True(fixture.Native.RemoveCalled);
        Assert.False(fixture.Timer.Running);
    }

    [Fact]
    public void NcDestroyUnregisterFailureReportsOnlyAfterUiDispatch()
    {
        var fixture = new Fixture(); fixture.Native.UnregisterFailuresRemaining = 1;
        using var service = fixture.Create(); Assert.True(service.Install()); Assert.True(service.Activate(RecordingShortcutSettings.Default));

        var forwarded = fixture.Native.Callback!(123, HotkeyService.WmNcDestroy, 0, 0);

        Assert.Equal(77, forwarded);
        Assert.Null(service.ActiveRegistrationId);
        Assert.False(fixture.Timer.Running);
        Assert.Empty(fixture.Errors);
        fixture.Dispatcher.Drain();
        Assert.Single(fixture.Errors);
    }

    [Fact]
    public void OperationsAssertTheOwningUiThread()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { service.AdvanceActionBoundary(); }
            catch (Exception error) { failure = error; }
        });
        thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        var ownership = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("UI thread", ownership.Message);
    }

    [Fact]
    public void ExternalAdmissionIsImmutableThreadSafeAndIndependentOfStandardEnabledSetting()
    {
        var fixture = new Fixture(); using var service = fixture.Create();
        var beforeInstall = service.CaptureExternalAdmission();
        Assert.False(beforeInstall.CanStart);
        Assert.True(service.Install());

        ExternalHoldAdmissionSnapshot? installed = null;
        var reader = new Thread(() => installed = service.CaptureExternalAdmission());
        reader.Start();
        Assert.True(reader.Join(TimeSpan.FromSeconds(5)));
        Assert.NotNull(installed);
        Assert.True(installed.CanStart);
        var disabled = RecordingShortcutSettings.Default with { Enabled = false };
        Assert.True(service.Activate(disabled));

        var afterDisabledStandard = service.CaptureExternalAdmission();
        Assert.True(afterDisabledStandard.CanStart);
        Assert.NotEqual(installed.Generation, afterDisabledStandard.Generation);
        Assert.True(installed.CanStart);
    }

    [Fact]
    public void ExternalPressRejectsUninstalledStaleCanStopUnavailableAndTerminalReceipts()
    {
        var fixture = new Fixture(); using var service = fixture.Create();
        var uninstalled = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.False(service.TryBeginExternalHold(uninstalled));
        AssertCancelled(uninstalled);

        Assert.True(service.Install());
        var staleAdmission = service.CaptureExternalAdmission();
        service.AdvanceActionBoundary();
        var stale = fixture.Receipt(staleAdmission);
        Assert.False(service.TryBeginExternalHold(stale));
        AssertCancelled(stale);

        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStop);
        var canStop = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.False(service.TryBeginExternalHold(canStop));
        AssertCancelled(canStop);

        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
        var unavailable = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.False(service.TryBeginExternalHold(unavailable));
        AssertCancelled(unavailable);

        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var terminal = fixture.Receipt(service.CaptureExternalAdmission());
        service.Dispose();
        Assert.False(service.TryBeginExternalHold(terminal));
        AssertCancelled(terminal);
        Assert.Empty(fixture.Actions);
    }

    [Fact]
    public void ExternalHoldUsesExistingTicketWithoutStartingStandardTimer()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        Assert.True(service.Activate(RecordingShortcutSettings.Default with { Enabled = false }));
        var receipt = fixture.Receipt(service.CaptureExternalAdmission());

        Assert.True(service.TryBeginExternalHold(receipt));

        var action = Assert.Single(fixture.Actions);
        Assert.Equal(HotkeyActionKind.HoldPressed, action.Kind);
        Assert.NotNull(action.Ticket);
        Assert.True(service.IsGestureActive(action.Ticket));
        Assert.False(fixture.Timer.Running);
    }

    [Fact]
    public void ReleaseOrCancellationBeforeUiPressNeverEnqueuesForLater()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var released = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(released.TryRelease());
        Assert.False(service.TryBeginExternalHold(released));
        Assert.True(service.EndExternalHold(released));

        var cancelled = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(cancelled.Cancel(RightCtrlCancelReason.Combination));
        Assert.False(service.TryBeginExternalHold(cancelled));
        Assert.True(service.EndExternalHold(cancelled));

        Assert.Empty(fixture.Actions);
        Assert.False(service.HasActiveGesture);
    }

    [Fact]
    public void StandardAndExternalHoldsRejectEachOtherWithoutChangingStandardReleaseKind()
    {
        var standardFixture = new Fixture(); using var standardService = standardFixture.Create(); Assert.True(standardService.Install());
        var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
        Assert.True(standardService.Activate(settings)); standardFixture.Native.Down.UnionWith([0x11, 0x12, 0x20]);
        standardFixture.Send(standardService.ActiveRegistrationId!.Value, settings.Chord, standardFixture.Native.Tick + 1);
        standardFixture.Dispatcher.Drain();
        var rejectedExternal = standardFixture.Receipt(standardService.CaptureExternalAdmission());
        Assert.False(standardService.TryBeginExternalHold(rejectedExternal));
        AssertCancelled(rejectedExternal);
        standardFixture.Native.Down.Clear(); standardFixture.Clock = 50; standardFixture.Timer.Fire();
        Assert.Equal(new[] { HotkeyActionKind.HoldPressed, HotkeyActionKind.HoldReleased },
            standardFixture.Actions.Select(action => action.Kind));

        var externalFixture = new Fixture(); using var externalService = externalFixture.Create(); Assert.True(externalService.Install());
        Assert.True(externalService.Activate(settings));
        var external = externalFixture.Receipt(externalService.CaptureExternalAdmission());
        Assert.True(externalService.TryBeginExternalHold(external));
        externalFixture.Native.Down.UnionWith([0x11, 0x12, 0x20]);
        externalFixture.Send(externalService.ActiveRegistrationId!.Value, settings.Chord, externalFixture.Native.Tick + 1);
        externalFixture.Dispatcher.Drain();
        Assert.Single(externalFixture.Actions);
        Assert.False(externalFixture.Timer.Running);
    }

    [Fact]
    public void AdmissionChangesDuringOwnedExternalHoldPreventNewPressWithoutInvalidatingTicket()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var receipt = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(receipt));
        var ticket = Assert.Single(fixture.Actions).Ticket!;

        service.AdvanceActionBoundary();
        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);

        Assert.False(service.CaptureExternalAdmission().CanStart);
        Assert.True(receipt.IsActive);
        Assert.True(service.IsGestureActive(ticket));
        var later = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.False(service.TryBeginExternalHold(later));
        AssertCancelled(later);
    }

    [Fact]
    public void ExternalEndRequiresMatchingTerminalReceiptAndEmitsCancellationOnlyOnce()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var receipt = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(receipt));
        var ticket = Assert.Single(fixture.Actions).Ticket!;

        Assert.False(service.EndExternalHold(receipt));
        Assert.True(service.IsGestureActive(ticket));
        var stale = fixture.Receipt(service.CaptureExternalAdmission());
        stale.Cancel(RightCtrlCancelReason.EvidenceLost);
        Assert.True(service.EndExternalHold(stale));
        Assert.True(service.IsGestureActive(ticket));

        receipt.Cancel(RightCtrlCancelReason.Combination);
        Assert.True(service.EndExternalHold(receipt));
        Assert.Equal(HotkeyActionKind.HoldCancelled, fixture.Actions[1].Kind);
        Assert.Same(ticket, fixture.Actions[1].Ticket);
        Assert.False(service.EndExternalHold(receipt));
        Assert.Equal(2, fixture.Actions.Count);
    }

    [Fact]
    public void GenuineExternalReleaseEmitsReleaseOnceAndRevocationPreventsLateBind()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var receipt = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(receipt));
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        Assert.True(receipt.TryRelease());

        Assert.True(service.EndExternalHold(receipt));
        Assert.Equal(HotkeyActionKind.HoldReleased, fixture.Actions[1].Kind);
        Assert.False(service.BindRecorder(ticket,
            new(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1)));
        Assert.False(service.EndExternalHold(receipt));
    }

    [Fact]
    public void MatchingExternalEndAdvancesGenerationAndRejectsPreviouslyCapturedPress()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var admission = service.CaptureExternalAdmission();
        var active = fixture.Receipt(admission);
        var queuedBeforeEnd = fixture.Receipt(admission);
        Assert.True(service.TryBeginExternalHold(active));
        active.TryRelease();

        Assert.True(service.EndExternalHold(active));

        Assert.NotEqual(admission.Generation, service.CaptureExternalAdmission().Generation);
        Assert.False(service.TryBeginExternalHold(queuedBeforeEnd));
        AssertCancelled(queuedBeforeEnd);
    }

    [Fact]
    public void InvalidatedExternalTicketRetainsExactRecorderTargetForCancellationDecision()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var receipt = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(receipt));
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(service.BindRecorder(ticket, starting));

        service.InvalidateTicket(ticket);

        Assert.False(service.IsGestureActive(ticket));
        AssertCancelled(receipt);
        Assert.Equal(HoldRecorderAction.Cancel, service.ReleaseRecorder(ticket, starting, cancel: true));
        Assert.Equal(HoldRecorderAction.None, service.ReleaseRecorder(ticket, starting, cancel: true));
    }

    [Fact]
    public void MatchingRecordingCancelsOrStopsByDispositionAndStaleSnapshotDoesNotDetachTarget()
    {
        var cancelFixture = new Fixture(); using var cancelService = cancelFixture.Create(); Assert.True(cancelService.Install());
        var cancelReceipt = cancelFixture.Receipt(cancelService.CaptureExternalAdmission());
        Assert.True(cancelService.TryBeginExternalHold(cancelReceipt));
        var cancelTicket = Assert.Single(cancelFixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(cancelService.BindRecorder(cancelTicket, starting));
        Assert.Equal(HoldRecorderAction.None, cancelService.ReleaseRecorder(cancelTicket,
            new(Guid.NewGuid(), Guid.NewGuid(), SessionState.Recording, 2), cancel: true));
        Assert.Equal(HoldRecorderAction.Cancel,
            cancelService.ReleaseRecorder(cancelTicket, starting with { State = SessionState.Recording }, cancel: true));

        var releaseFixture = new Fixture(); using var releaseService = releaseFixture.Create(); Assert.True(releaseService.Install());
        var releaseReceipt = releaseFixture.Receipt(releaseService.CaptureExternalAdmission());
        Assert.True(releaseService.TryBeginExternalHold(releaseReceipt));
        var releaseTicket = Assert.Single(releaseFixture.Actions).Ticket!;
        var releaseStarting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(releaseService.BindRecorder(releaseTicket, releaseStarting));
        Assert.Equal(HoldRecorderAction.Stop,
            releaseService.ReleaseRecorder(releaseTicket, releaseStarting with { State = SessionState.Recording }));
    }

    [Fact]
    public void TargetDetachmentAndDisposeRevokeExternalReceiptsSafely()
    {
        var fixture = new Fixture(); var service = fixture.Create(); Assert.True(service.Install());
        var detached = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(detached));
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(service.BindRecorder(ticket, starting));

        Assert.True(service.RefreshRecorderTarget(
            new(Guid.NewGuid(), Guid.NewGuid(), SessionState.Recording, 2)));
        AssertCancelled(detached);
        service.InvalidateTicket(ticket);
        service.InvalidateTicket(ticket);

        Assert.True(service.EndExternalHold(detached));
        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var closing = fixture.Receipt(service.CaptureExternalAdmission());
        Assert.True(service.TryBeginExternalHold(closing));
        service.Dispose();
        service.Dispose();
        AssertCancelled(closing);
        Assert.False(service.HasActiveGesture);
    }

    [Fact]
    public async Task ThousandEnableDisableCyclesLeakNoRegistrationsTicketsOrTimers()
    {
        var fixture = new Fixture(); using var service = fixture.Create(); Assert.True(service.Install());
        var enabled = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Ctrl+Right"), RecordingShortcutMode.Hold);
        var disabled = enabled with { Enabled = false };
        for (var index = 0; index < 1_000; index++)
        {
            Assert.True((await service.SaveAsync(enabled, _ => Task.CompletedTask, () => false)).Saved);
            fixture.Native.Down.UnionWith([0x11, 0x27]);
            fixture.Send(service.ActiveRegistrationId!.Value, enabled.Chord, fixture.Native.Tick + 1); fixture.Dispatcher.Drain();
            fixture.Native.Down.Clear(); fixture.Clock += 50; fixture.Timer.Fire();
            Assert.True((await service.SaveAsync(disabled, _ => Task.CompletedTask, () => false)).Saved);
        }
        Assert.Empty(fixture.Native.Registered); Assert.False(fixture.Timer.Running); Assert.Equal(0, service.ActiveTicketCount);
    }

    private sealed class Fixture
    {
        internal FakeNative Native { get; init; } = new();
        internal readonly FakeDispatcher Dispatcher = new();
        internal readonly FakeTimer Timer = new();
        internal readonly List<HotkeyAction> Actions = [];
        internal readonly List<string> Errors = [];
        internal long Clock;
        private long _receiptSequence;

        internal HotkeyService Create(HotkeyRegistrationScope scope = HotkeyRegistrationScope.Recording) =>
            new(123, Native, Dispatcher, Timer, () => Clock, Actions.Add, Errors.Add, scope);
        internal RightCtrlHoldReceipt Receipt(ExternalHoldAdmissionSnapshot admission) =>
            new(1, ++_receiptSequence, admission.Generation, Clock);
        internal nint Send(int id, RecordingShortcutChord chord, uint messageTime)
        {
            Native.MessageTime = messageTime;
            var payload = (nint)(((long)chord.VirtualKey << 16) | (uint)chord.Modifiers);
            return Native.Callback!(123, HotkeyService.WmHotkey, id, payload);
        }
    }

    private static void AssertCancelled(RightCtrlHoldReceipt receipt)
    {
        Assert.True(receipt.TryPeekEnd(out var end));
        Assert.Equal(RightCtrlHoldEndKind.Cancelled, end.Kind);
    }

    private sealed class FakeNative : IHotkeyNative
    {
        internal bool InstallSucceeds = true, RejectRegistrations, RemoveCalled, RemoveSucceeds = true, ThrowOnMessageTime;
        internal int UnregisterFailuresRemaining;
        internal uint Tick = 100, MessageTime;
        internal short? OverrideKeyState;
        internal HotkeySubclassCallback? Callback;
        internal readonly Dictionary<int, (uint Modifiers, int Key)> Registered = [];
        internal readonly List<(int Id, uint Modifiers, int Key)> RegisterAttempts = [];
        internal readonly HashSet<int> Down = [];
        internal readonly List<int> KeyReads = [];

        public bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        { Callback = callback; return InstallSucceeds; }
        public bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        { RemoveCalled = true; return RemoveSucceeds; }
        public bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey)
        { RegisterAttempts.Add((id, modifiers, virtualKey)); if (RejectRegistrations) return false; Registered[id] = (modifiers, virtualKey); return true; }
        public bool UnregisterHotKey(nint hwnd, int id)
        { if (UnregisterFailuresRemaining-- > 0) return false; return Registered.Remove(id); }
        public nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam) => 77;
        public uint GetMessageTime() => ThrowOnMessageTime ? throw new InvalidOperationException("message clock") : MessageTime;
        public uint GetTickCount() => Tick;
        public short GetAsyncKeyState(int virtualKey)
        { KeyReads.Add(virtualKey); return OverrideKeyState ?? (short)(Down.Contains(virtualKey) ? 0x8000 : 0); }
    }

    private sealed class FakeDispatcher : IHotkeyDispatcher
    {
        private readonly Queue<Action> _work = new();
        internal bool Throw;
        public bool TryEnqueue(Action action) { if (Throw) throw new InvalidOperationException("dispatch"); _work.Enqueue(action); return true; }
        internal void Drain() { while (_work.TryDequeue(out var action)) action(); }
    }

    private sealed class FakeTimer : IHotkeyTimer
    {
        private Action? _tick;
        internal bool Running;
        public void Start(TimeSpan interval, Action tick) { Assert.Equal(TimeSpan.FromMilliseconds(50), interval); _tick = tick; Running = true; }
        public void Stop() { Running = false; _tick = null; }
        internal void Fire() { if (Running) _tick!(); }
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
            }) { IsBackground = true, Name = "HotkeyService test UI thread" };
            thread.Start();
            Assert.True(finished.Wait(TimeSpan.FromSeconds(10)), "The managed UI-thread test pump timed out.");
            if (failure is not null) throw new Xunit.Sdk.XunitException("Managed UI-thread test failed", failure);
        }
    }
}
