using WhisperDesk_App;
using WhisperDesk.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class LegacyPreferencesImportAppFlowTests
{
    [Theory]
    [InlineData("import")]
    [InlineData("export")]
    public async Task ContentOnlyTransferUsesRealCoreOperationThroughReservationAndCompletesOnce(string operation)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db"); await CreateLegacyDatabaseAsync(source);
            await using (var db = new SqliteConnection($"Data Source={source}")) { await db.OpenAsync(); await using var c = db.CreateCommand(); c.CommandText = "INSERT INTO snippets VALUES (1,'legacy','payload');"; await c.ExecuteNonQueryAsync(); }
            var paths = new AppPaths(Path.Combine(root, "native")); var store = new NativeStore(paths); await store.InitializeAsync(); if (operation == "export") await store.AddSnippetAsync("native", "payload");
            var editor = new VocabularyEditorState("General", "General"); using var recorder = new SemaphoreSlim(1, 1); using var ui = new SemaphoreSlim(1, 1); DataOperationReservation? reservation = null; var writes = new VocabularyWriteCoordinator(ui, editor, () => false, () => reservation?.IsHeld == true); reservation = new DataOperationReservation(recorder, () => writes.FreezeForTransfer().GetAwaiter().GetResult(), writes.EndTransfer); using var lifetime = reservation; Assert.True(reservation.TryBegin(() => true)); Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));
            var transfer = new NativeDataTransfer(paths); var output = Path.Combine(root, "export.json"); var preparation = 0; var releases = 0; var publication = 0;
            if (operation == "import") { var report = await transfer.ImportLegacyAsync(source, DataTransferCategories.Snippets); Assert.Equal(1, report.ImportedSnippets); Assert.Single(await store.ListSnippetsAsync()); }
            else { var report = await transfer.ExportAsync(output, DataTransferCategories.Snippets); Assert.True(report.ExportedSnippets >= 1); Assert.True(File.Exists(output)); }
            var completion = new DataOperationCompletion(reservation, () => false); if (await completion.CompleteAsync(() => { Assert.Equal(0, recorder.CurrentCount); Assert.True(reservation.IsHeld); Assert.True(editor.IsFrozenForTransfer); Assert.False(editor.TryBeginEntryWrite("during", "blocked", out _, out _)); preparation++; return Task.CompletedTask; }, () => { publication++; return Task.CompletedTask; })) releases++;
            Assert.Equal(1, preparation); Assert.Equal(1, releases); Assert.Equal(1, publication); Assert.False(reservation.IsHeld); Assert.Equal(1, recorder.CurrentCount); Assert.False(editor.IsFrozenForTransfer); Assert.True(editor.TryBeginEntryWrite("after", "release", out var ticket, out _)); await writes.StartAsync(ticket, () => store.AddVocabularyAsync("General", ticket.Spoken, ticket.Replacement), () => store.ListVocabularyAsync(), _ => { }, _ => { }, () => { }, () => { }); Assert.Single(await store.ListVocabularyAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
    [Fact]
    public void SharedReservationOwnsTheRealRecorderGateAndFreezeLifetime()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var frozen = 0; var thawed = 0;
        using var reservation = new DataOperationReservation(gate, () => frozen++, () => thawed++);
        Assert.True(reservation.TryBegin(() => true));
        Assert.False(reservation.TryBegin(() => true));
        Assert.Equal(1, frozen); Assert.Equal(0, thawed); Assert.Equal(0, gate.CurrentCount);
        Assert.True(reservation.Release());
        Assert.Equal(1, thawed); Assert.Equal(1, gate.CurrentCount);
        Assert.False(reservation.Release());
    }

    [Fact]
    public async Task DataOperationCompletionKeepsReservationHeldUntilPreparationAndPublishesOnce()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var reservation = new DataOperationReservation(gate, () => { }, () => { });
        Assert.True(reservation.TryBegin(() => true));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var completion = new DataOperationCompletion(reservation, () => false);
        var task = completion.CompleteAsync(async () =>
        {
            entered.SetResult();
            await proceed.Task;
            Assert.True(reservation.IsHeld);
        }, () => { published++; return Task.CompletedTask; });
        await entered.Task;
        Assert.True(reservation.IsHeld);
        Assert.Equal(0, published);
        proceed.SetResult();
        Assert.True(await task);
        Assert.False(reservation.IsHeld);
        Assert.Equal(1, published);
    }

    [Fact]
    public async Task DataOperationCompletionCloseDuringPreparationDoesNotReleaseOrPublish()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var reservation = new DataOperationReservation(gate, () => { }, () => { });
        Assert.True(reservation.TryBegin(() => true));
        var terminal = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var completion = new DataOperationCompletion(reservation, () => terminal);
        var task = completion.CompleteAsync(async () => { entered.SetResult(); await proceed.Task; terminal = true; }, () => { published++; return Task.CompletedTask; });
        await entered.Task;
        terminal = true;
        proceed.SetResult();
        Assert.False(await task);
        Assert.True(reservation.IsHeld);
        Assert.Equal(0, published);
        reservation.Dispose();
        Assert.False(reservation.IsHeld);
    }

    [Fact]
    public void RawVocabularyDraftConflictPreservesWhitespaceAndUsesEmptyNewEntryBaseline()
    {
        var original = new VocabularyEditDraft(7, "general", "hello", "world", 1);
        Assert.True(VocabularyEditorState.IsVisibleDraftConflict(original, " hello", "world"));
        Assert.False(VocabularyEditorState.IsVisibleDraftConflict(original, "hello", "world"));
        Assert.True(VocabularyEditorState.IsVisibleDraftConflict(null, "new", "replacement"));
        Assert.False(VocabularyEditorState.IsVisibleDraftConflict(null, "", ""));
    }

    [Fact]
    public async Task TypedConsumerReconcilerUsesAffectedCategoriesEvenWhenCountsAreZero()
    {
        var calls = new List<string>();
        var affected = new LegacyImportAffectedState(
            new HashSet<LegacyPreferenceId>(),
            DataTransferCategories.History | DataTransferCategories.Vocabulary | DataTransferCategories.Snippets);
        var reconciler = new LegacyImportConsumerReconciler();
        var result = await reconciler.ReconcileAsync(affected, new(
            Vocabulary: _ => { calls.Add("vocabulary"); return Task.FromResult(LegacyImportReconciliationResult.Success()); },
            Grammar: _ => { calls.Add("grammar"); return Task.FromResult(LegacyImportReconciliationResult.Success()); },
            History: _ => { calls.Add("history"); return Task.FromResult(LegacyImportReconciliationResult.Success()); },
            Snippets: _ => { calls.Add("snippets"); return Task.FromResult(LegacyImportReconciliationResult.Success()); }));

        Assert.True(result.Reconciled);
        Assert.Equal(["vocabulary", "grammar", "history", "snippets"], calls);
    }

    [Fact]
    public async Task ProductionImportControllerResolvesUncertainOutcomeAndReconcilesTheSameFlow()
    {
        var retained = 0; var released = 0; var reconciled = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => Task.FromResult(new LegacyImportExecutionResult(
                LegacyImportExecutionStatus.OutcomeUncertain,
                new LegacyPreferenceImportResult([], [], false, LegacyPreferencesCommitStatus.OutcomeUncertain))),
            (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(
                LegacyImportOutcomeResolutionStatus.Committed,
                [LegacyPreferenceId.GrammarLevel], DataTransferCategories.None)),
            _ => { retained++; return Task.CompletedTask; },
            () => { released++; return Task.CompletedTask; },
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (execution, _) => new LegacyImportConsumerAdapters(Grammar: _ =>
            {
                Assert.True(execution.IsCommitted); reconciled++;
                return Task.FromResult(LegacyImportReconciliationResult.Success());
            }));

        var result = await controller.ExecuteAsync(null, null);

        Assert.Equal(LegacyImportControllerState.Completed, result.State);
        Assert.Equal(1, reconciled); Assert.Equal(1, released); Assert.Equal(0, retained);
        Assert.Contains(LegacyPreferenceId.GrammarLevel, result.Execution.CoreResult!.Imported);
    }

    [Fact]
    public async Task ProductionImportControllerRetainsTheOperationWhenConsumerReconciliationFails()
    {
        var retained = 0; var released = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => Task.FromResult(new LegacyImportExecutionResult(
                LegacyImportExecutionStatus.Committed,
                new LegacyPreferenceImportResult([LegacyPreferenceId.RecordingShortcut], [], true, LegacyPreferencesCommitStatus.Committed))),
            (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(
                LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
            _ => { retained++; return Task.CompletedTask; },
            () => { released++; return Task.CompletedTask; },
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(Shortcut: _ =>
                Task.FromResult(LegacyImportReconciliationResult.Failed(
                    "shortcut", "The active recording shortcut could not be rebound."))));

        var result = await controller.ExecuteAsync(null, null);

        Assert.Equal(LegacyImportControllerState.ReconciliationBlocked, result.State);
        Assert.Equal(1, retained); Assert.Equal(0, released);
        Assert.Equal("shortcut", result.Reconciliation!.Consumer);
    }

    [Fact]
    public async Task ProductionImportControllerSuppressesPublicationAfterTerminalClose()
    {
        var reconciled = 0; var retained = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => Task.FromResult(new LegacyImportExecutionResult(
                LegacyImportExecutionStatus.Committed,
                new LegacyPreferenceImportResult([LegacyPreferenceId.GrammarLevel], [], true, LegacyPreferencesCommitStatus.Committed))),
            (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(
                LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
            _ => { retained++; return Task.CompletedTask; },
            () => Task.CompletedTask,
            isTerminal: () => true,
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(Grammar: _ => { reconciled++; return Task.FromResult(LegacyImportReconciliationResult.Success()); }));

        var result = await controller.ExecuteAsync(null, null);

        Assert.Equal(LegacyImportControllerState.Terminal, result.State);
        Assert.Equal(0, reconciled); Assert.Equal(1, retained);
    }

    [Fact]
    public async Task ProductionImportControllerChecksRealAdmissionBeforeAwaitAndBlocksOnDrainFailure()
    {
        var guardReserved = true;
        var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => { executed++; return Task.FromResult(new LegacyImportExecutionResult(LegacyImportExecutionStatus.Committed)); },
            (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            admissionAvailable: () => guardReserved,
            drain: _ =>
            {
                Assert.True(guardReserved);
                drainEntered.SetResult();
                return Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.PendingWriteFailed, "draft remains pending"));
            },
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters());

        var result = await controller.ExecuteAsync(null, null);

        await drainEntered.Task;
        Assert.Equal(LegacyImportControllerState.NotCommitted, result.State);
        Assert.Equal(LegacyImportExecutionStatus.DrainBlocked, result.Execution.Status);
        Assert.Equal(0, executed);
    }

    [Fact]
    public async Task ProductionImportControllerRunsEveryTypedConsumerAndRetainsOnFirstRealFailure()
    {
        var calls = new List<string>();
        var retained = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => Task.FromResult(new LegacyImportExecutionResult(
                LegacyImportExecutionStatus.Committed,
                new LegacyPreferenceImportResult([
                    LegacyPreferenceId.RecordingShortcut,
                    LegacyPreferenceId.GrammarLevel,
                    LegacyPreferenceId.VadEnabled
                ], [], true, LegacyPreferencesCommitStatus.Committed))),
            (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
            _ => { retained++; return Task.CompletedTask; },
            () => Task.CompletedTask,
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(
                Shortcut: _ => { calls.Add("shortcut"); return Task.FromResult(LegacyImportReconciliationResult.Success("shortcut")); },
                Grammar: _ => { calls.Add("grammar"); return Task.FromResult(LegacyImportReconciliationResult.Failed("grammar", "dictionary preparation failed")); },
                Vad: _ => { calls.Add("vad"); return Task.FromResult(LegacyImportReconciliationResult.Success("vad")); }));

        var result = await controller.ExecuteAsync(null, null);

        Assert.Equal(LegacyImportControllerState.ReconciliationBlocked, result.State);
        Assert.Equal(["shortcut", "grammar"], calls);
        Assert.Equal(1, retained);
        Assert.Equal("grammar", result.Reconciliation!.Consumer);
    }

    [Fact]
    public async Task ProductionImportControllerCloseDuringResolverAwaitRetainsWithoutPublishingOrReleasing()
    {
        var terminal = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0; var retained = 0; var released = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => Task.FromResult(new LegacyImportExecutionResult(
                LegacyImportExecutionStatus.OutcomeUncertain,
                new LegacyPreferenceImportResult([], [], false, LegacyPreferencesCommitStatus.OutcomeUncertain))),
            async (_, _) => { entered.SetResult(); await release.Task; return new(LegacyImportOutcomeResolutionStatus.NotCommitted, [], DataTransferCategories.None); },
            _ => { retained++; return Task.CompletedTask; },
            () => { released++; return Task.CompletedTask; },
            isTerminal: () => terminal,
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(Grammar: _ => { published++; return Task.FromResult(LegacyImportReconciliationResult.Success()); }));

        var running = controller.ExecuteAsync(null, null);
        await entered.Task;
        terminal = true;
        release.SetResult();
        var result = await running;

        Assert.Equal(LegacyImportControllerState.Terminal, result.State);
        Assert.Equal(0, published); Assert.Equal(1, retained); Assert.Equal(0, released);
    }

    [Fact]
    public async Task ProductionImportControllerCloseDuringConsumerAwaitSuppressesLaterConsumers()
    {
        var terminal = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>(); var retained = 0; var released = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) => Task.FromResult(new LegacyImportExecutionResult(
                LegacyImportExecutionStatus.Committed,
                new LegacyPreferenceImportResult([LegacyPreferenceId.GrammarLevel, LegacyPreferenceId.VadEnabled], [], true, LegacyPreferencesCommitStatus.Committed))),
            (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
            _ => { retained++; return Task.CompletedTask; },
            () => { released++; return Task.CompletedTask; },
            isTerminal: () => terminal,
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(
                Grammar: async _ => { calls.Add("grammar-entered"); entered.SetResult(); await release.Task; return LegacyImportReconciliationResult.Success("grammar"); },
                Vad: _ => { calls.Add("views"); return Task.FromResult(LegacyImportReconciliationResult.Success("views")); }));

        var running = controller.ExecuteAsync(null, null);
        await entered.Task;
        terminal = true;
        release.SetResult();
        var result = await running;

        Assert.Equal(LegacyImportControllerState.Terminal, result.State);
        Assert.Equal(["grammar-entered"], calls);
        Assert.Equal(1, retained); Assert.Equal(0, released);
    }

    [Fact]
    public async Task ProductionImportControllerRetryUsesTheSameConsumerPipelineWithoutReexecutingCore()
    {
        var executions = 0; var reconciles = 0; var released = 0;
        var controller = new LegacyPreferencesImportController(
            (_, _, _) =>
            {
                executions++;
                return Task.FromResult(new LegacyImportExecutionResult(
                    LegacyImportExecutionStatus.Committed,
                    new LegacyPreferenceImportResult([LegacyPreferenceId.GrammarLevel], [], true,
                        LegacyPreferencesCommitStatus.Committed)));
            }, (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(
                LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
            _ => Task.CompletedTask, () => { released++; return Task.CompletedTask; },
            reconciler: new LegacyImportConsumerReconciler(),
            consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(
                Grammar: _ =>
                {
                    reconciles++;
                    return Task.FromResult(reconciles == 1
                        ? LegacyImportReconciliationResult.Failed("grammar", "retry required")
                        : LegacyImportReconciliationResult.Success("grammar"));
                }));

        var first = await controller.ExecuteAsync(null, null);
        Assert.Equal(LegacyImportControllerState.ReconciliationBlocked, first.State);
        var second = await controller.RetryAsync();
        Assert.Equal(LegacyImportControllerState.Completed, second.State);
        Assert.Equal(1, executions);
        Assert.Equal(2, reconciles);
        Assert.Equal(1, released);
    }

    [Theory]
    [InlineData(LegacyPreferenceId.RecordingShortcut, LegacyPreferenceId.ActiveVocabularyProfile)]
    [InlineData(LegacyPreferenceId.GrammarLevel, LegacyPreferenceId.ActiveVocabularyProfile)]
    [InlineData(LegacyPreferenceId.VadEnabled, LegacyPreferenceId.ActiveVocabularyProfile)]
    [InlineData(LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceId.GrammarLevel)]
    public void PendingDraftConflictsExcludeOnlyCoupledSelectionsAndPreserveUnrelatedImport(
        LegacyPreferenceId conflicted, LegacyPreferenceId unrelated)
    {
        var decisions = new LegacyPreferencesImportDecisions([
            new(conflicted, true), new(unrelated, true)]);
        var filtered = LegacyPreferencesImportAppFlow.ExcludePendingDraftConflicts(
            decisions, new HashSet<LegacyPreferenceId> { conflicted });

        Assert.False(filtered.ShouldImport(conflicted));
        Assert.True(filtered.ShouldImport(unrelated));
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, true)]
    [InlineData(true, false, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false, false)]
    [InlineData(false, false, true, false, false, false, false)]
    [InlineData(false, false, false, true, false, false, false)]
    [InlineData(false, false, false, false, true, false, false)]
    [InlineData(false, false, false, false, false, true, false)]
    public void AdmissionRequiresEveryLiveOperationToBeIdle(bool terminal, bool dataBusy, bool modelBusy,
        bool loading, bool recorderBusy, bool gesture, bool expected) =>
        Assert.Equal(expected, LegacyPreferencesImportAppFlow.CanStart(terminal, dataBusy, modelBusy, loading, recorderBusy, gesture));

    [Fact]
    public void PreferenceSurfaceIsExplicitAndLicenseIsSeparate()
    {
        Assert.Equal(
            [
                LegacyPreferenceId.RecordingShortcut,
                LegacyPreferenceId.ActiveVocabularyProfile,
                LegacyPreferenceId.GrammarLevel,
                LegacyPreferenceId.GrammarCustomWords,
                LegacyPreferenceId.GrammarEnabled,
                LegacyPreferenceId.VadEnabled,
                LegacyPreferenceId.VadTrailingSilence,
                LegacyPreferenceId.SavedLicense,
                LegacyPreferenceId.CleanupEnabled,
                LegacyPreferenceId.CleanupSmartSpacing,
                LegacyPreferenceId.CleanupDisabledApps,
                LegacyPreferenceId.CleanupPerAppInstructions
            ], LegacyPreferencesImportAppFlow.SelectablePreferenceIds);
        Assert.Equal("Saved license", LegacyPreferencesImportAppFlow.Label(LegacyPreferenceId.SavedLicense));
    }

    [Fact]
    public void SelectionStateDefaultsToNoImportAndNoAcknowledgements()
    {
        var state = new LegacyPreferenceSelection(LegacyPreferenceId.GrammarLevel);
        Assert.False(state.Import);
        Assert.False(state.ConfirmDestinationConflict);
        Assert.False(state.ConfirmRequiresNativeEnable);
        Assert.False(state.EnableGlobalShortcut);
        Assert.False(state.PreserveNativeHoldMode);
        Assert.Null(state.SelectedShortcutSource);
    }

    [Fact]
    public async Task ComposedWorkflowUsesTheReservedSessionAndTypedConsumersBeforeRelease()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var decisions = new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, Import: true)], historyPrivacyAcknowledged: true);

            using var gate = new SemaphoreSlim(1, 1);
            using var reservation = new DataOperationReservation(gate, () => { }, () => { });
            Assert.True(reservation.TryBegin(() => true));
            var executeCalls = 0; var consumerCalls = 0; var releaseCalls = 0;
            var workflow = new LegacyImportWorkflow(
                session,
                selected => new LegacyPreferencesImportController(
                    (_, _, _) =>
                    {
                        executeCalls++;
                        // This callback models MainPage's actual Core-attempt
                        // boundary; candidate registration happens earlier.
                        session.MarkConsumed();
                        return Task.FromResult(new LegacyImportExecutionResult(
                            LegacyImportExecutionStatus.Committed,
                            new LegacyPreferenceImportResult(
                                [LegacyPreferenceId.ActiveVocabularyProfile], [], true,
                                LegacyPreferencesCommitStatus.Committed)));
                    },
                    (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(
                        LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
                    _ => Task.CompletedTask,
                    () => { releaseCalls++; Assert.True(reservation.Release()); return Task.CompletedTask; },
                    admissionAvailable: () => gate.CurrentCount == 0,
                    drain: _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
                    reconciler: new LegacyImportConsumerReconciler(),
                    consumerAdapters: (_, _) => new LegacyImportConsumerAdapters(
                        Vocabulary: _ =>
                        {
                            consumerCalls++;
                            return Task.FromResult(LegacyImportReconciliationResult.Success("vocabulary"));
                        })),
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));

            var result = await workflow.ConfirmAsync(decisions, DataTransferCategories.None, null, null);

            Assert.Equal(LegacyImportWorkflowState.Completed, result.Presentation.State);
            Assert.Equal(1, executeCalls);
            Assert.Equal(1, consumerCalls);
            Assert.Equal(1, releaseCalls);
            Assert.Equal(1, gate.CurrentCount);
            Assert.True(session.IsConsumed);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task RunPreviewReopensTheSameSessionAfterLateConflictAndUsesOneControllerAttempt()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var decisions = new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, Import: true)], historyPrivacyAcknowledged: true);
            var drains = 0; var dialogs = 0; var executes = 0;
            var workflow = new LegacyImportWorkflow(session, selected => new LegacyPreferencesImportController(
                (_, _, _) => { executes++; session.MarkConsumed(); return Task.FromResult(new LegacyImportExecutionResult(LegacyImportExecutionStatus.NotCommitted)); },
                (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.NotCommitted, [], DataTransferCategories.None)),
                _ => Task.CompletedTask, () => Task.CompletedTask,
                reconciler: new LegacyImportConsumerReconciler(),
                consumerAdapters: (_, _) => new LegacyImportConsumerAdapters()),
                _ => Task.FromResult(new LegacyImportDrainResult(++drains == 1
                    ? LegacyImportDrainStatus.PendingWriteFailed : LegacyImportDrainStatus.Clean,
                    "draft remains pending")));

            var result = await workflow.RunPreviewAsync(
                _ => { dialogs++; return Task.FromResult<LegacyPreferencesImportDecisions?>(dialogs == 1 ? decisions : new LegacyPreferencesImportDecisions([new(LegacyPreferenceId.ActiveVocabularyProfile, Import: false)], true)); },
                (_, _) => Task.FromResult<RecordingShortcutSettings?>(new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)),
                () => null, _ => DataTransferCategories.None);

            Assert.Equal(2, dialogs);
            Assert.Equal(1, executes);
            Assert.Equal(LegacyImportWorkflowState.NotCommitted, result.Presentation.State);
            Assert.False(session.IsDisposed);
        }
        finally { /* NativeDataTransfer may retain an SQLite handle until process teardown. */ }
    }

    [Fact]
    public async Task ComposedWorkflowKeepsLateContentConflictInTheSamePreviewWithoutCallingCore()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                Categories = DataTransferCategories.Vocabulary
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.Vocabulary);
            var decisions = new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, Import: true)], historyPrivacyAcknowledged: true);
            var factoryCalls = 0;
            var workflow = new LegacyImportWorkflow(
                session,
                _ => { factoryCalls++; throw new InvalidOperationException("Core must not be reached while reviewing a late draft."); },
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.RuntimeDraftDirty,
                    "vocabulary draft remains visible")
                {
                    PendingEditConflicts = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                    PendingContentCategories = DataTransferCategories.Vocabulary
                }));

            var result = await workflow.ConfirmAsync(decisions, DataTransferCategories.Vocabulary, null, null);

            Assert.Equal(LegacyImportWorkflowState.ReviewRequired, result.Presentation.State);
            Assert.Equal(0, factoryCalls);
            Assert.NotNull(session.Decisions);
            Assert.True(session.Decisions!.ShouldImport(LegacyPreferenceId.ActiveVocabularyProfile));
            Assert.Equal(DataTransferCategories.Vocabulary, session.Decisions.FinalContentCategories);
            Assert.Contains(result.Presentation.Issues, issue =>
                issue.Id == LegacyPreferenceId.ActiveVocabularyProfile &&
                issue.Status == LegacyPreferenceStatus.PendingEditConflict);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ComposedWorkflowPresentsSettledNotCommittedAfterReadOnlyResolution()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var decisions = new LegacyPreferencesImportDecisions([
                new(LegacyPreferenceId.ActiveVocabularyProfile, Import: true)], historyPrivacyAcknowledged: true);
            using var gate = new SemaphoreSlim(1, 1);
            using var reservation = new DataOperationReservation(gate, () => { }, () => { });
            Assert.True(reservation.TryBegin(() => true));
            var workflow = new LegacyImportWorkflow(
                session,
                _ => new LegacyPreferencesImportController(
                    (_, _, _) =>
                    {
                        session.MarkConsumed();
                        return Task.FromResult(new LegacyImportExecutionResult(
                            LegacyImportExecutionStatus.OutcomeUncertain,
                            new LegacyPreferenceImportResult([], [], false,
                                LegacyPreferencesCommitStatus.OutcomeUncertain)));
                    },
                    (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(
                        LegacyImportOutcomeResolutionStatus.NotCommitted, [], DataTransferCategories.None)),
                    _ => Task.CompletedTask,
                    () => { Assert.True(reservation.Release()); return Task.CompletedTask; },
                    admissionAvailable: () => gate.CurrentCount == 0,
                    drain: _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
                    reconciler: new LegacyImportConsumerReconciler(),
                    consumerAdapters: (_, _) => new LegacyImportConsumerAdapters()),
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));

            var result = await workflow.ConfirmAsync(decisions, DataTransferCategories.None, null, null);

            Assert.Equal(LegacyImportWorkflowState.NotCommitted, result.Presentation.State);
            Assert.Contains("recording", result.Presentation.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(LegacyImportExecutionStatus.NotCommitted, result.ControllerResult!.Execution.Status);
            Assert.Equal(LegacyPreferencesCommitStatus.NotCommitted,
                result.ControllerResult.Execution.CoreResult!.Outcome);
            Assert.Equal(1, gate.CurrentCount);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ProductionPlanPreviewDefaultsUncheckedAndRequiresExplicitChordAndAcknowledgement()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId>
                {
                    LegacyPreferenceId.RecordingShortcut,
                    LegacyPreferenceId.ActiveVocabularyProfile
                }
            });

            var items = LegacyPreferencesImportAppFlow.BuildPreviewItems(plan);
            Assert.All(items, item => Assert.False(item.IsSelected));
            var shortcut = Assert.Single(items, item => item.Id == LegacyPreferenceId.RecordingShortcut);
            Assert.True(shortcut.RequiresExplicitChoice);
            Assert.Equal(2, shortcut.ShortcutCandidates.Count(candidate => candidate.Status == LegacyPreferenceStatus.Ready));

            var selected = new[]
            {
                new LegacyPreferenceSelection(LegacyPreferenceId.RecordingShortcut, Import: true, SelectedShortcutSource: "Alt+R"),
                new LegacyPreferenceSelection(LegacyPreferenceId.ActiveVocabularyProfile, Import: true)
            };
            var withoutAcknowledgement = LegacyPreferencesImportAppFlow.BuildDecisions(plan, selected, false);
            Assert.False(withoutAcknowledgement.IsValid);
            Assert.Contains(withoutAcknowledgement.Issues, issue => issue.Id == LegacyPreferenceId.Container);

            var withAcknowledgement = LegacyPreferencesImportAppFlow.BuildDecisions(plan, selected, true);
            Assert.True(withAcknowledgement.IsValid);
            Assert.True(withAcknowledgement.Decisions!.ShouldImport(LegacyPreferenceId.RecordingShortcut));
            Assert.Equal("Alt+R", withAcknowledgement.Decisions.SelectedShortcutSource);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task PreviewSessionRejectsOneCandidateThenPreservesUnrelatedChoices()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId>
                {
                    LegacyPreferenceId.RecordingShortcut,
                    LegacyPreferenceId.ActiveVocabularyProfile
                }
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var first = session.Capture([
                new(LegacyPreferenceId.RecordingShortcut, true, SelectedShortcutSource: "Alt+R"),
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)], true);
            Assert.True(first.IsValid);
            session.RejectShortcutCandidate("Alt+R");
            var second = session.Capture([
                new(LegacyPreferenceId.RecordingShortcut, true, SelectedShortcutSource: "Ctrl+R"),
                new(LegacyPreferenceId.ActiveVocabularyProfile, true)], true);
            Assert.True(second.IsValid);
            Assert.Equal("Ctrl+R", second.Decisions!.SelectedShortcutSource);
            Assert.True(second.Decisions.ShouldImport(LegacyPreferenceId.ActiveVocabularyProfile));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ProductionPlanPreviewSurfacesDestinationConflictUntilExplicitConfirmation()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var paths = new AppPaths(Path.Combine(root, "native"));
            var native = new NativeStore(paths);
            await native.InitializeAsync();
            await native.SetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, "Native");
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile }
            });
            var item = Assert.Single(LegacyPreferencesImportAppFlow.BuildPreviewItems(plan));
            Assert.Equal(LegacyPreferenceStatus.DestinationConflict, item.Status);
            var selection = new LegacyPreferenceSelection(LegacyPreferenceId.ActiveVocabularyProfile, Import: true);
            Assert.False(LegacyPreferencesImportAppFlow.BuildDecisions(plan, [selection], true).IsValid);
            var confirmed = selection with { ConfirmDestinationConflict = true };
            Assert.True(LegacyPreferencesImportAppFlow.BuildDecisions(plan, [confirmed], true).IsValid);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ProductionShortcutDecisionCarriesSeparateEnableAndHoldChoicesAndRejectsUnknownChord()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source, "{\"hotkeys\":{\"record\":\"Alt+R\"}}");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var native = new NativeStore(paths);
            await native.InitializeAsync();
            await native.SetSettingAsync(RecordingShortcutSettings.EnabledKey, "false");
            await native.SetSettingAsync(RecordingShortcutSettings.ChordKey, "Ctrl+X");
            await native.SetSettingAsync(RecordingShortcutSettings.ModeKey, "hold");
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.RecordingShortcut }
            });

            var item = Assert.Single(LegacyPreferencesImportAppFlow.BuildPreviewItems(plan));
            Assert.Equal(LegacyPreferenceStatus.DestinationConflict, item.Status);
            var unknown = new LegacyPreferenceSelection(LegacyPreferenceId.RecordingShortcut,
                Import: true, ConfirmDestinationConflict: true, SelectedShortcutSource: "F12");
            var rejected = LegacyPreferencesImportAppFlow.BuildDecisions(plan, [unknown], true);
            Assert.False(rejected.IsValid);
            Assert.Contains(rejected.Issues, issue => issue.Status == LegacyPreferenceStatus.Unavailable);

            var selected = new LegacyPreferenceSelection(LegacyPreferenceId.RecordingShortcut,
                Import: true, ConfirmDestinationConflict: true, EnableGlobalShortcut: true,
                PreserveNativeHoldMode: true, SelectedShortcutSource: "Alt+R");
            var result = LegacyPreferencesImportAppFlow.BuildDecisions(plan, [selected], true);
            Assert.True(result.IsValid);
            var decision = result.Decisions!.Decisions[LegacyPreferenceId.RecordingShortcut];
            Assert.True(decision.EnableGlobalShortcut);
            Assert.True(decision.PreserveNativeHoldMode);
            Assert.Equal("Alt+R", decision.SelectedShortcutSource);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ProductionProfilePreviewUsesEmptyProfileNoticeForVocabularyFlow()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskAppFlowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await CreateLegacyDatabaseAsync(source);
            var transfer = new NativeDataTransfer(new AppPaths(Path.Combine(root, "native")));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                Categories = DataTransferCategories.Vocabulary
            });
            var notice = LegacyPreferencesImportAppFlow.EmptyProfileNotice(plan, DataTransferCategories.Vocabulary);
            Assert.NotNull(notice);
            Assert.Contains("empty profile", notice!, StringComparison.OrdinalIgnoreCase);
            Assert.Null(LegacyPreferencesImportAppFlow.EmptyProfileNotice(plan, DataTransferCategories.None));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void PreparationFailurePresentationIsFiniteAndDisclosesRetainedCleanup()
    {
        var failure = new LegacyPreferencesPreparationException(
            LegacyPreferencesPreparationFailureReason.SnapshotInspection,
            LegacyPreferencesPreparationCleanupStatus.Retained,
            wasCancelled: true);
        var text = LegacyPreferencesImportAppFlow.DescribePreparationFailure(failure);
        Assert.Contains("cancelled before a plan was available", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("retained safely", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SnapshotInspection", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompletionTerminalOrRetainedSkipsPreparationAndPublication(bool terminal, bool retainForReconciliation)
    {
        using var recorder = new SemaphoreSlim(1, 1); var editor = new VocabularyEditorState("General", "General"); using var reservation = new DataOperationReservation(recorder, () => { editor.FreezeForTransfer(); }, editor.UnfreezeAfterTransfer); Assert.True(reservation.TryBegin(() => true));
        var prepared = 0; var published = 0; var completion = new DataOperationCompletion(reservation, () => terminal);
        var result = await completion.CompleteAsync(() => { prepared++; return Task.CompletedTask; }, () => { published++; return Task.CompletedTask; }, retainForReconciliation);
        Assert.False(result); Assert.Equal(0, prepared); Assert.Equal(0, published); Assert.True(reservation.IsHeld); Assert.True(editor.IsFrozenForTransfer); Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _)); reservation.Dispose(); reservation.Dispose(); Assert.Equal(1, recorder.CurrentCount); Assert.False(reservation.IsHeld);
    }

    [Theory]
    [InlineData(LegacyPreferencesPreparationCleanupStatus.Retained, true)]
    [InlineData(LegacyPreferencesPreparationCleanupStatus.Unavailable, false)]
    public async Task PreparationFailureWarningIsFiniteAndNormalReservationCompletionStillReleases(LegacyPreferencesPreparationCleanupStatus cleanup, bool cancelled)
    {
        using var recorder = new SemaphoreSlim(1, 1); using var reservation = new DataOperationReservation(recorder, () => { }, () => { }); Assert.True(reservation.TryBegin(() => true));
        var failure = new LegacyPreferencesPreparationException(LegacyPreferencesPreparationFailureReason.SnapshotInspection, cleanup, cancelled);
        var text = LegacyPreferencesImportAppFlow.DescribePreparationFailure(failure);
        Assert.DoesNotContain("private-sentinel", text, StringComparison.Ordinal); Assert.DoesNotContain("inner-detail", text, StringComparison.Ordinal); Assert.Contains(cleanup == LegacyPreferencesPreparationCleanupStatus.Retained ? "retained" : "unavailable", text, StringComparison.OrdinalIgnoreCase);
        var completion = new DataOperationCompletion(reservation, () => false); var released = await completion.CompleteAsync(() => Task.CompletedTask, () => Task.CompletedTask);
        Assert.True(released); Assert.False(reservation.IsHeld); Assert.Equal(1, recorder.CurrentCount);
    }

    [Fact]
    public async Task ProductionCoordinatorChecksAdmissionBeforeDrainAndBlocksDirtySettlements()
    {
        var drainCalls = 0; var commitCalls = 0;
        var blocked = new LegacyPreferencesImportCoordinator(
            admissionAvailable: () => false,
            drain: _ => { drainCalls++; return Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)); },
            commit: _ => { commitCalls++; return Task.FromResult(new LegacyPreferenceImportResult([], [], true, LegacyPreferencesCommitStatus.Committed)); });
        var blockedResult = await blocked.ExecuteAsync(null, null);
        Assert.Equal(LegacyImportExecutionStatus.AdmissionBlocked, blockedResult.Status);
        Assert.Equal(0, drainCalls); Assert.Equal(0, commitCalls);

        var dirty = new LegacyPreferencesImportCoordinator(
            admissionAvailable: () => true,
            drain: _ => { drainCalls++; return Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.RuntimeDraftDirty, "draft retained")); },
            commit: _ => { commitCalls++; return Task.FromResult(new LegacyPreferenceImportResult([], [], true, LegacyPreferencesCommitStatus.Committed)); });
        var dirtyResult = await dirty.ExecuteAsync(null, null);
        Assert.Equal(LegacyImportExecutionStatus.DrainBlocked, dirtyResult.Status);
        Assert.Equal("draft retained", dirtyResult.Detail);
        Assert.Equal(1, drainCalls); Assert.Equal(0, commitCalls);
    }

    [Fact]
    public async Task ProductionCoordinatorFreezesBeforeDrainAndKeepsLateWriteFailureVisible()
    {
        var frozen = false; var commitCalls = 0;
        var coordinator = new LegacyPreferencesImportCoordinator(
            admissionAvailable: () => true,
            drain: _ =>
            {
                Assert.True(frozen);
                return Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.PendingWriteFailed, "late publication did not settle"));
            },
            commit: _ => { commitCalls++; return Task.FromResult(new LegacyPreferenceImportResult([], [], true, LegacyPreferencesCommitStatus.Committed)); });

        // This is the same ordering used by the MainPage adapter: freeze
        // ownership synchronously, then enter the asynchronous drain.
        frozen = true;
        var result = await coordinator.ExecuteAsync(null, null);

        Assert.Equal(LegacyImportExecutionStatus.DrainBlocked, result.Status);
        Assert.Contains("late publication", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, commitCalls);
    }

    [Fact]
    public async Task ProductionCoordinatorDoesNotRetryUncertainEqualShortcutOutcome()
    {
        var commitCalls = 0;
        var coordinator = new LegacyPreferencesImportCoordinator(
            () => true,
            _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
            _ =>
            {
                commitCalls++;
                return Task.FromResult(new LegacyPreferenceImportResult([], [], false, LegacyPreferencesCommitStatus.OutcomeUncertain));
            });
        var current = RecordingShortcutSettings.Default;

        var result = await coordinator.ExecuteAsync(current, current);

        Assert.Equal(LegacyImportExecutionStatus.OutcomeUncertain, result.Status);
        Assert.Equal(1, commitCalls);
        Assert.False(result.IsCommitted);
    }

    [Fact]
    public async Task ProductionCoordinatorRechecksReciprocalAdmissionAfterAsyncDrain()
    {
        var admission = true; var commitCalls = 0;
        var coordinator = new LegacyPreferencesImportCoordinator(
            () => admission,
            _ =>
            {
                admission = false;
                return Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean));
            },
            _ => { commitCalls++; return Task.FromResult(new LegacyPreferenceImportResult([], [], true, LegacyPreferencesCommitStatus.Committed)); });

        var result = await coordinator.ExecuteAsync(null, null);

        Assert.Equal(LegacyImportExecutionStatus.AdmissionBlocked, result.Status);
        Assert.Equal(0, commitCalls);
    }

    [Fact]
    public void CommittedVocabularySnapshotUpdatesAuthorityWithoutErasingEditorDraft()
    {
        var state = new VocabularyEditorState("Sales", "Sales");
        var before = new VocabularyEntry(7, "Sales", "spoken", "replacement");
        var draft = state.BeginEdit(before.Id, [before]);
        Assert.NotNull(draft);
        var resolution = VocabularyEditorState.ResolveStartup(
            [new VocabularyEntry(9, "Imported", "new", "value")], "Imported");

        state.ApplyCommittedSnapshot(resolution);

        Assert.Equal("Imported", state.CurrentProfile);
        Assert.Equal("Imported", state.RememberedProfile);
        Assert.Equal(before.Id, state.EditingEntryId);
        Assert.Equal(draft!.Value.EditorRevision, state.EditorRevision);
        Assert.False(state.IsMutationPending);
    }

    internal static Task CreateLegacyDatabaseAsync(string path) =>
        CreateLegacyDatabaseAsync(path, "{\"hotkeys\":{\"record\":\"Ctrl+R,Alt+R\"},\"vocabulary\":{\"active_profile\":\"Sales\"}}");

    internal static async Task CreateLegacyDatabaseAsync(string path, string config)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT INTO schema_info(key,value) VALUES('version','5');
            CREATE TABLE records(id TEXT,type TEXT,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT,metadata TEXT);
            CREATE TABLE vocabulary(id INTEGER,profile TEXT,spoken TEXT,replacement TEXT);
            CREATE TABLE snippets(id INTEGER,name TEXT,content TEXT);
            CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT INTO settings(key,value) VALUES('app_config',$config);
            """;
        command.Parameters.AddWithValue("$config", config);
        await command.ExecuteNonQueryAsync();
    }
}
