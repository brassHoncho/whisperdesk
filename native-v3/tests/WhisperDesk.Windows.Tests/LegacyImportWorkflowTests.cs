using Microsoft.Data.Sqlite;
using WhisperDesk_App;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class LegacyImportWorkflowTests
{
    [Fact]
    public async Task GrammarConsumerReplacementUsesExistingFlowAndRetriesWithoutReinitializing()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source, "{\"hotkeys\":{\"record\":\"Alt+A\"}}");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var store = new NativeStore(paths); await store.InitializeAsync();
            var editor = new VocabularyEditorState("General", "General");
            using var recorderGate = new SemaphoreSlim(1, 1); using var uiDataGate = new SemaphoreSlim(1, 1);
            DataOperationReservation? reservation = null;
            var writes = new VocabularyWriteCoordinator(uiDataGate, editor, () => false, () => reservation?.IsHeld == true);
            reservation = new DataOperationReservation(recorderGate, () => writes.FreezeForTransfer().GetAwaiter().GetResult(), writes.EndTransfer);
            using var reservationLifetime = reservation; Assert.True(reservation.TryBegin(() => true));
            Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));

            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.RecordingShortcut }
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var started = new List<int>(); var executeCalls = 0; var retained = 0; var released = 0; var published = 0;
            var flow = GrammarInsertionAppFlowTests.CreateReconciliationTestFlow(2, out started);
            flow.LoadSettings(new Dictionary<string, string?>(), []); await flow.InitializeAsync(0x20);
            var workflow = new LegacyImportWorkflow(session, _ => new LegacyPreferencesImportController(
                (_, _, _) => { executeCalls++; session.MarkConsumed(); return Task.FromResult(new LegacyImportExecutionResult(
                    LegacyImportExecutionStatus.Committed,
                    new LegacyPreferenceImportResult([LegacyPreferenceId.RecordingShortcut], [], true, LegacyPreferencesCommitStatus.Committed))); },
                (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
                _ => { retained++; return Task.CompletedTask; },
                async () => { var completion = new DataOperationCompletion(reservation, () => false); if (await completion.CompleteAsync(() => Task.CompletedTask, () => { published++; return Task.CompletedTask; })) released++; },
                new LegacyImportConsumerReconciler(),
                (_, _) => new LegacyImportConsumerAdapters(Shortcut: async _ =>
                {
                    var result = await flow.ReplaceInvocationKeyForReconciliationAsync(0x41);
                    return result.IsReconciled ? LegacyImportReconciliationResult.Success("shortcut") : LegacyImportReconciliationResult.Failed("shortcut", "synthetic replacement failure");
                }),
                admissionAvailable: () => reservation.IsHeld,
                isTerminal: () => false),
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));
            var prompts = 0;
            var initial = await workflow.RunPreviewAsync(_ =>
            {
                prompts++; Assert.True(prompts <= 1);
                var captured = session.Capture([new(LegacyPreferenceId.RecordingShortcut, true, ConfirmDestinationConflict: true, SelectedShortcutSource: "Alt+A")], true);
                Assert.True(captured.IsValid); return Task.FromResult<LegacyPreferencesImportDecisions?>(captured.Decisions);
            }, (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ?? new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)),
            () => new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle), _ => DataTransferCategories.None);
            void AssertBlocked(LegacyImportWorkflowResult result)
            {
                Assert.Equal(LegacyImportWorkflowState.ReconciliationBlocked, result.Presentation.State);
                Assert.True(result.Presentation.RetryAvailable); Assert.False(result.Presentation.AdmissionReleased);
                Assert.Equal(0, recorderGate.CurrentCount); Assert.True(reservation.IsHeld); Assert.True(editor.IsFrozenForTransfer);
                Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _)); Assert.Null(flow.BeginCapture(RecorderVadStartSource.Button, "en"));
            }
            AssertBlocked(initial); Assert.Equal(1, executeCalls); Assert.Equal(1, retained);
            var retry1 = await workflow.RetryAsync(); AssertBlocked(retry1); Assert.Equal(1, executeCalls); Assert.Equal(2, retained);
            var retry2 = await workflow.RetryAsync();
            Assert.Equal(LegacyImportWorkflowState.Completed, retry2.Presentation.State); Assert.False(retry2.Presentation.RetryAvailable); Assert.True(retry2.Presentation.AdmissionReleased);
            Assert.Equal(1, executeCalls); Assert.Equal(2, retained); Assert.Equal(1, released); Assert.Equal(1, published); Assert.False(reservation.IsHeld); Assert.False(editor.IsFrozenForTransfer);
            var admission = flow.BeginCapture(RecorderVadStartSource.Button, "en"); Assert.NotNull(admission); flow.CancelUnboundCapture(admission!);
            Assert.Equal([0x20, 0x41], started);
            Assert.True(editor.TryBeginEntryWrite("after", "release", out var ticket, out _));
            await writes.StartAsync(ticket, () => store.AddVocabularyAsync("General", ticket.Spoken, ticket.Replacement), () => store.ListVocabularyAsync(), _ => { }, _ => { }, () => { }, () => { });
            Assert.Single(await store.ListVocabularyAsync());
            await flow.BeginShutdown();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task VadConsumerReloadPublishesEffectiveSettingsOnlyAfterSuccessfulLoad()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db"); await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source, "{\"vad\":{\"enabled\":true,\"silence_threshold_ms\":3100}}");
            var paths = new AppPaths(Path.Combine(root, "native")); var store = new NativeStore(paths); await store.InitializeAsync();
            var flow = new RecorderVadAppFlow(); flow.Load(new Dictionary<string, string?> { [RecorderVadSettings.EnabledKey] = "false", [RecorderVadSettings.AutoStopKey] = "false", [RecorderVadSettings.TrailingSilenceMsKey] = "2200" });
            var previous = flow.Effective; var imported = new Dictionary<string, string?> { [RecorderVadSettings.EnabledKey] = "true", [RecorderVadSettings.AutoStopKey] = "true", [RecorderVadSettings.TrailingSilenceMsKey] = "3100" };
            using var recorderGate = new SemaphoreSlim(1, 1); using var uiDataGate = new SemaphoreSlim(1, 1); var editor = new VocabularyEditorState("General", "General"); DataOperationReservation? reservation = null;
            var writes = new VocabularyWriteCoordinator(uiDataGate, editor, () => false, () => reservation?.IsHeld == true); reservation = new DataOperationReservation(recorderGate, () => writes.FreezeForTransfer().GetAwaiter().GetResult(), writes.EndTransfer); using var lifetime = reservation; Assert.True(reservation.TryBegin(() => true)); Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));
            var transfer = new NativeDataTransfer(paths); await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.VadEnabled, LegacyPreferenceId.VadTrailingSilence } }); using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var reads = 0; var executes = 0; var retained = 0; var released = 0; var published = 0;
            var workflow = new LegacyImportWorkflow(session, _ => new LegacyPreferencesImportController((_, _, _) => { executes++; session.MarkConsumed(); return Task.FromResult(new LegacyImportExecutionResult(LegacyImportExecutionStatus.Committed, new LegacyPreferenceImportResult([LegacyPreferenceId.VadEnabled, LegacyPreferenceId.VadTrailingSilence], [], true, LegacyPreferencesCommitStatus.Committed))); }, (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)), _ => { retained++; return Task.CompletedTask; }, async () => { var completion = new DataOperationCompletion(reservation, () => false); if (await completion.CompleteAsync(() => Task.CompletedTask, () => { published++; return Task.CompletedTask; })) released++; }, new LegacyImportConsumerReconciler(), (_, _) => new LegacyImportConsumerAdapters(Vad: _ => { if (Interlocked.Increment(ref reads) == 1) return Task.FromException<LegacyImportReconciliationResult>(new IOException("synthetic settings read failure")); flow.Load(imported); return Task.FromResult(LegacyImportReconciliationResult.Success("vad")); }), isTerminal: () => false, admissionAvailable: () => reservation.IsHeld), _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));
            var initial = await workflow.RunPreviewAsync(_ => { var captured = session.Capture([new(LegacyPreferenceId.VadEnabled, true), new(LegacyPreferenceId.VadTrailingSilence, true)], true); Assert.True(captured.IsValid); return Task.FromResult<LegacyPreferencesImportDecisions?>(captured.Decisions); }, (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ?? new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)), () => new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle), _ => DataTransferCategories.None);
            Assert.Equal(LegacyImportWorkflowState.ReconciliationBlocked, initial.Presentation.State); Assert.Equal(previous, flow.Effective); Assert.True(initial.Presentation.RetryAvailable); Assert.False(initial.Presentation.AdmissionReleased); Assert.Equal(0, recorderGate.CurrentCount); Assert.True(reservation.IsHeld); Assert.True(editor.IsFrozenForTransfer); Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _)); Assert.False(flow.TryCreateRequest(false, RecorderVadStartSource.Button, new RecorderConfiguration("Nemo", "runtime", "model", new string('a', 64)), "mic", "general", [], new TestProvider(), null, out _));
            var recovered = await workflow.RetryAsync(); Assert.Equal(LegacyImportWorkflowState.Completed, recovered.Presentation.State); Assert.Equal(new RecorderVadOptions(true, true, 3100), flow.Effective); Assert.Equal(2, reads); Assert.Equal(1, executes); Assert.Equal(1, retained); Assert.Equal(1, released); Assert.Equal(1, published); Assert.False(reservation.IsHeld); Assert.False(editor.IsFrozenForTransfer); Assert.False(recovered.Presentation.RetryAvailable);
            Assert.True(editor.TryBeginEntryWrite("after", "release", out var ticket, out _)); await writes.StartAsync(ticket, () => store.AddVocabularyAsync("General", ticket.Spoken, ticket.Replacement), () => store.ListVocabularyAsync(), _ => { }, _ => { }, () => { }, () => { }); Assert.Single(await store.ListVocabularyAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private sealed class TestProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new("test", "Test", ProviderDestination.Local, false, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new TranscriptionResult(request.SessionId, "", "test", 0));
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("resolver")]
    [InlineData("consumer")]
    [InlineData("completion")]
    public async Task TerminalDuringFullWorkflowBoundaryRetainsReservationAndSuppressesNormalPublication(string target)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db"); await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source, "{\"grammar\":{\"enabled\":true,\"level\":\"high\"}}");
            var paths = new AppPaths(Path.Combine(root, "native")); var store = new NativeStore(paths); await store.InitializeAsync();
            var transfer = new NativeDataTransfer(paths); await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.GrammarLevel } }); using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.None);
            var editor = new VocabularyEditorState("General", "General"); using var recorder = new SemaphoreSlim(1, 1); using var ui = new SemaphoreSlim(1, 1); DataOperationReservation? reservation = null;
            var writes = new VocabularyWriteCoordinator(ui, editor, () => false, () => reservation?.IsHeld == true); reservation = new DataOperationReservation(recorder, () => writes.FreezeForTransfer().GetAwaiter().GetResult(), writes.EndTransfer); using var lifetime = reservation; Assert.True(reservation.TryBegin(() => true)); Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var terminal = false; var execute = 0; var resolve = 0; var retained = 0; var released = 0; var published = 0; var calls = new List<string>();
            async Task Pause(string name) { calls.Add(name); entered.TrySetResult(); await proceed.Task; }
            var workflow = new LegacyImportWorkflow(session, _ => new LegacyPreferencesImportController(
                async (_, _, _) => { execute++; session.MarkConsumed(); if (target == "commit") await Pause("commit"); return new LegacyImportExecutionResult(target == "resolver" ? LegacyImportExecutionStatus.OutcomeUncertain : LegacyImportExecutionStatus.Committed, new LegacyPreferenceImportResult([LegacyPreferenceId.GrammarLevel], [], target != "resolver", target == "resolver" ? LegacyPreferencesCommitStatus.OutcomeUncertain : LegacyPreferencesCommitStatus.Committed)); },
                async (_, _) => { resolve++; await Pause("resolver"); return new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.Committed, [LegacyPreferenceId.GrammarLevel], DataTransferCategories.None); },
                _ => { retained++; return Task.CompletedTask; },
                async () => { var completion = new DataOperationCompletion(reservation, () => terminal); if (await completion.CompleteAsync(async () => { if (target == "completion") await Pause("completion"); }, () => { published++; return Task.CompletedTask; })) released++; },
                new LegacyImportConsumerReconciler(),
                (_, _) => new LegacyImportConsumerAdapters(Grammar: async _ => { if (target == "consumer") await Pause("consumer"); return LegacyImportReconciliationResult.Success("grammar"); }),
                isTerminal: () => terminal), _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));
            var running = workflow.RunPreviewAsync(_ => { var captured = session.Capture([new(LegacyPreferenceId.GrammarLevel, true)], true); Assert.True(captured.IsValid); return Task.FromResult<LegacyPreferencesImportDecisions?>(captured.Decisions); }, (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ?? new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)), () => new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle), _ => DataTransferCategories.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); terminal = true; proceed.SetResult(); var result = await running;
            Assert.Equal(LegacyImportWorkflowState.Terminal, result.Presentation.State); Assert.False(result.Presentation.AdmissionReleased); Assert.False(result.Presentation.RetryAvailable); Assert.Equal(target == "completion" ? 0 : 1, retained); Assert.Equal(0, released); Assert.Equal(0, published); Assert.Equal(0, recorder.CurrentCount); Assert.True(reservation.IsHeld); Assert.True(editor.IsFrozenForTransfer); Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _)); Assert.Contains(target, calls);
            reservation.Dispose(); reservation.Dispose(); Assert.Equal(1, recorder.CurrentCount); Assert.False(reservation.IsHeld);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
    [Theory]
    [InlineData("shortcut")]
    [InlineData("grammar")]
    [InlineData("vad")]
    public async Task LateSettingsConflictReopensAndCommitsUnrelatedSnippets(string kind)
    {
        var id = kind switch { "shortcut" => LegacyPreferenceId.RecordingShortcut, "grammar" => LegacyPreferenceId.GrammarEnabled, _ => LegacyPreferenceId.VadEnabled };
        var config = kind switch
        {
            "shortcut" => "{\"hotkeys\":{\"record\":\"Alt+R\"}}",
            "grammar" => "{\"grammar\":{\"level\":\"high\",\"custom_words\":[],\"enabled\":false}}",
            _ => "{\"vad\":{\"enabled\":true,\"silence_threshold_ms\":500}}"
        };
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db"); await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source, config);
            await using (var db = new SqliteConnection($"Data Source={source}")) { await db.OpenAsync(); await using var c = db.CreateCommand(); c.CommandText = "INSERT INTO snippets VALUES (1,'snippet','kept');"; await c.ExecuteNonQueryAsync(); }
            var paths = new AppPaths(Path.Combine(root, "native")); var store = new NativeStore(paths); await store.InitializeAsync();
            var settingKey = kind switch { "shortcut" => RecordingShortcutSettings.ChordKey, "grammar" => GrammarSettingsCodec.EnabledKey, _ => RecorderVadSettings.EnabledKey };
            await store.SetSettingAsync(settingKey, kind == "shortcut" ? "Ctrl+X" : kind == "grammar" ? "true" : "false");
            var editor = new VocabularyEditorState("General", "General"); using var recorder = new SemaphoreSlim(1, 1); using var ui = new SemaphoreSlim(1, 1);
            DataOperationReservation? reservation = null; var writes = new VocabularyWriteCoordinator(ui, editor, () => false, () => reservation?.IsHeld == true);
            reservation = new DataOperationReservation(recorder, () => writes.FreezeForTransfer().GetAwaiter().GetResult(), writes.EndTransfer); using var lifetime = reservation; Assert.True(reservation.TryBegin(() => true));
            var transfer = new NativeDataTransfer(paths); await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions { Selected = new HashSet<LegacyPreferenceId> { id }, Categories = DataTransferCategories.Snippets });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.Snippets); var drainCalls = 0; var prompts = 0; var core = 0; var snippetHeld = false; LegacyPreferencesImportDecisions? selected = null;
            var controller = new LegacyPreferencesImportController(async (_, _, token) => { core++; session.MarkConsumed(); var r = await transfer.CommitPreparedLegacyImportAsync(plan, selected!, token); return new(r.IsSuccess ? LegacyImportExecutionStatus.Committed : LegacyImportExecutionStatus.NotCommitted, r); },
                (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.NotCommitted, [], DataTransferCategories.None)), _ => Task.CompletedTask,
                async () => { var completion = new DataOperationCompletion(reservation, () => false); await completion.CompleteAsync(() => Task.CompletedTask, () => Task.CompletedTask); }, new LegacyImportConsumerReconciler(),
                (_, _) => new LegacyImportConsumerAdapters(
                    Grammar: _ => Task.FromResult(LegacyImportReconciliationResult.Success("grammar")),
                    Vad: _ => Task.FromResult(LegacyImportReconciliationResult.Success("vad")),
                    Snippets: async token => { snippetHeld = reservation.IsHeld; _ = await store.ListSnippetsAsync(token); return LegacyImportReconciliationResult.Success("snippets"); }));
            var workflow = new LegacyImportWorkflow(session, _ => controller, _ => { var n = ++drainCalls; return Task.FromResult(n == 1 ? new LegacyImportDrainResult(LegacyImportDrainStatus.Clean) { PendingEditConflicts = new HashSet<LegacyPreferenceId> { id } } : new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)); });
            var result = await workflow.RunPreviewAsync(_ => { prompts++; Assert.True(prompts <= 2); if (prompts == 2) { Assert.False(session.Decisions!.ShouldImport(id)); Assert.False(session.Decisions.ConfirmsConflict(id)); Assert.Contains(session.Issues, issue => issue.Id == id && issue.Status == LegacyPreferenceStatus.PendingEditConflict); Assert.True(session.FinalContentCategories.HasFlag(DataTransferCategories.Snippets)); } var import = prompts == 1; var captured = session.Capture([new(id, import, ConfirmDestinationConflict: import, ConfirmRequiresNativeEnable: kind == "grammar" && import, EnableGlobalShortcut: kind == "shortcut" && import, SelectedShortcutSource: kind == "shortcut" && import ? "Alt+R" : null)], true); Assert.True(captured.IsValid); session.SetFinalContentCategories(DataTransferCategories.Snippets); selected = captured.Decisions; return Task.FromResult<LegacyPreferencesImportDecisions?>(captured.Decisions); },
                (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ?? new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)), () => null, _ => session.FinalContentCategories);
            Assert.Equal(LegacyImportWorkflowState.Completed, result.Presentation.State); Assert.Equal(2, prompts); Assert.Equal(2, drainCalls); Assert.Equal(1, core); Assert.True(snippetHeld); Assert.False(reservation.IsHeld); Assert.Single(await store.ListSnippetsAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
    [Theory]
    [InlineData("Found")]
    [InlineData("Absent")]
    [InlineData("Unavailable")]
    public async Task RealUncertainOutcomeRecoveryUsesRetryWithoutReplay(string outcomeKind)
    {
        var found = outcomeKind == "Found";
        var absent = outcomeKind == "Absent";
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var readbackUnavailable = true;
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source);
            await using (var db = new SqliteConnection($"Data Source={source}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO snippets VALUES (1,'snippet','kept');";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            var store = new NativeStore(paths);
            await store.InitializeAsync();
            var editor = new VocabularyEditorState("General", "General");
            using var recorderGate = new SemaphoreSlim(1, 1);
            using var uiDataGate = new SemaphoreSlim(1, 1);
            DataOperationReservation? reservation = null;
            var writes = new VocabularyWriteCoordinator(uiDataGate, editor, () => false, () => reservation?.IsHeld == true);
            reservation = new DataOperationReservation(recorderGate,
                () => writes.FreezeForTransfer().GetAwaiter().GetResult(), writes.EndTransfer);
            using var reservationLifetime = reservation;
            Assert.True(reservation.TryBegin(() => true));
            Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));

            var commitAttempts = 0;
            var transfer = new NativeDataTransfer(paths, new LegacyImportTestHooks(
                CommitAsync: async (transaction, _) =>
                {
                    commitAttempts++;
                    if (absent)
                        await transaction.RollbackAsync();
                    else
                        await transaction.CommitAsync();
                    throw new IOException("synthetic commit acknowledgement lost");
                },
                ReadbackFaultAsync: () => readbackUnavailable
                    ? Task.FromException(new IOException("synthetic readback unavailable"))
                    : Task.CompletedTask,
                CommitFailureSettlesRollback: absent));
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Snippets
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.Snippets);
            var decisions = new LegacyPreferencesImportDecisions([], true, DataTransferCategories.Snippets);
            var coreCalls = 0;
            var resolveCalls = 0;
            var retained = 0;
            var normalRelease = 0;
            var normalPublication = 0;
            var snippetHeld = false;
            var controller = new LegacyPreferencesImportController(
                async (_, _, token) =>
                {
                    coreCalls++;
                    session.MarkConsumed();
                    var imported = await transfer.CommitPreparedLegacyImportAsync(plan, decisions, token);
                    return new LegacyImportExecutionResult(
                        imported.Outcome == LegacyPreferencesCommitStatus.OutcomeUncertain
                            ? LegacyImportExecutionStatus.OutcomeUncertain
                            : LegacyImportExecutionStatus.NotCommitted,
                        imported);
                },
                async (receipt, token) =>
                {
                    resolveCalls++;
                    return await transfer.ResolveLegacyImportOutcomeAsync(receipt!, token);
                },
                _ => { retained++; return Task.CompletedTask; },
                async () =>
                {
                    var completion = new DataOperationCompletion(reservation, () => false);
                    if (await completion.CompleteAsync(() => Task.CompletedTask,
                        () => { normalPublication++; return Task.CompletedTask; }))
                        normalRelease++;
                },
                new LegacyImportConsumerReconciler(),
                (_, _) => new LegacyImportConsumerAdapters(Snippets: async token =>
                {
                    snippetHeld = reservation.IsHeld;
                    _ = await store.ListSnippetsAsync(token);
                    return LegacyImportReconciliationResult.Success("snippets");
                }));
            var workflow = new LegacyImportWorkflow(session, _ => controller,
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));

            var initial = await workflow.RunPreviewAsync(
                _ => Task.FromResult<LegacyPreferencesImportDecisions?>(decisions),
                (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ??
                    new RecordingShortcutSettings(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)),
                () => null,
                _ => DataTransferCategories.Snippets);
            Assert.Equal(LegacyImportWorkflowState.OutcomeUncertain, initial.Presentation.State);
            Assert.True(initial.Presentation.RetryAvailable);
            Assert.False(initial.Presentation.AdmissionReleased);
            Assert.Equal(1, commitAttempts);
            Assert.Equal(1, coreCalls);
            Assert.True(reservation.IsHeld);
            Assert.True(editor.IsFrozenForTransfer);
            Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));

            if (!string.Equals(outcomeKind, "Unavailable", StringComparison.Ordinal))
                readbackUnavailable = false;
            var recovered = await workflow.RetryAsync();

            Assert.Equal(2, resolveCalls);
            Assert.Equal(1, commitAttempts);
            Assert.Equal(1, coreCalls);
            if (found)
            {
                Assert.Equal(LegacyImportWorkflowState.Completed, recovered.Presentation.State);
                Assert.False(recovered.Presentation.RetryAvailable);
                Assert.True(recovered.Presentation.AdmissionReleased);
                Assert.True(snippetHeld);
                Assert.Equal(1, normalRelease);
                Assert.Equal(1, normalPublication);
                Assert.False(reservation.IsHeld);
                Assert.False(editor.IsFrozenForTransfer);
                Assert.Single(await store.ListSnippetsAsync());
            }
            else if (absent)
            {
                Assert.Equal(LegacyImportWorkflowState.NotCommitted, recovered.Presentation.State);
                Assert.False(recovered.Presentation.RetryAvailable);
                Assert.True(recovered.Presentation.AdmissionReleased);
                Assert.Equal(1, normalRelease);
                Assert.False(reservation.IsHeld);
                Assert.False(editor.IsFrozenForTransfer);
                Assert.Empty(await store.ListSnippetsAsync());
            }
            else
            {
                Assert.Equal(LegacyImportWorkflowState.OutcomeUncertain, recovered.Presentation.State);
                Assert.True(recovered.Presentation.RetryAvailable);
                Assert.False(recovered.Presentation.AdmissionReleased);
                Assert.Equal(1, retained);
                Assert.Equal(0, normalRelease);
                Assert.Equal(0, normalPublication);
                Assert.True(reservation.IsHeld);
                Assert.True(editor.IsFrozenForTransfer);
                Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));
            }

            if (found || absent)
            {
                Assert.True(editor.TryBeginEntryWrite("settled", "value", out var ticket, out _));
                await writes.StartAsync(ticket,
                    async () =>
                    {
                        if (ticket.EntryId is { } id)
                            await store.UpdateVocabularyAsync(new VocabularyEntry(id, ticket.Profile, ticket.Spoken, ticket.Replacement));
                        else
                            await store.AddVocabularyAsync(ticket.Profile, ticket.Spoken, ticket.Replacement);
                    },
                    () => store.ListVocabularyAsync(),
                    committed => editor.CompleteEntryWrite(ticket, true, committed.Refreshed),
                    _ => editor.CompleteEntryWrite(ticket, false, false),
                    () => editor.CompleteEntryWrite(ticket, false, false),
                    () => { });
                Assert.Single(await store.ListVocabularyAsync(), item => item.Spoken == "settled");
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task SoleShortcutCandidateRejectionReopensAndExplicitSkipCommitsSnippets()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source, "{\"hotkeys\":{\"record\":\"Alt+R\"}}");
            await using (var db = new SqliteConnection($"Data Source={source}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO snippets VALUES (1,'snippet','kept');";
                await command.ExecuteNonQueryAsync();
            }
            var paths = new AppPaths(Path.Combine(root, "native"));
            var store = new NativeStore(paths);
            await store.InitializeAsync();
            await store.SetSettingAsync(RecordingShortcutSettings.EnabledKey, "false");
            await store.SetSettingAsync(RecordingShortcutSettings.ChordKey, "Ctrl+X");
            await store.SetSettingAsync(RecordingShortcutSettings.ModeKey, "toggle");
            var currentShortcut = new RecordingShortcutSettings(false, RecordingShortcutChord.Parse("Ctrl+X"), RecordingShortcutMode.Toggle);
            var proposedShortcut = new RecordingShortcutSettings(true, RecordingShortcutChord.Parse("Alt+R"), RecordingShortcutMode.Toggle);
            var editor = new VocabularyEditorState("General", "General");
            using var recorderGate = new SemaphoreSlim(1, 1);
            using var uiDataGate = new SemaphoreSlim(1, 1);
            DataOperationReservation? reservation = null;
            var coordinatorWrites = new VocabularyWriteCoordinator(uiDataGate, editor, () => false, () => reservation?.IsHeld == true);
            reservation = new DataOperationReservation(recorderGate,
                () => coordinatorWrites.FreezeForTransfer().GetAwaiter().GetResult(),
                coordinatorWrites.EndTransfer);
            using var reservationLifetime = reservation;
            Assert.True(reservation.TryBegin(() => true));

            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.RecordingShortcut },
                Categories = DataTransferCategories.Snippets
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.Snippets);
            LegacyPreferencesImportDecisions? confirmed = null;
            var saveAttempts = 0;
            var coreCalls = 0;
            var snippetHeld = false;
            var prompts = 0;
            var coordinator = new LegacyPreferencesImportCoordinator(
                    () => reservation.IsHeld,
                    _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)),
                    async token =>
                    {
                        coreCalls++;
                        session.MarkConsumed();
                        return await transfer.CommitPreparedLegacyImportAsync(plan, confirmed!, token);
                    },
                    async (candidate, _, terminal) =>
                    {
                        saveAttempts++;
                        await Task.CompletedTask;
                        return new HotkeySaveResult(false, false, "Recording shortcut is unavailable.");
                    });
            var workflow = new LegacyImportWorkflow(session,
                decisions => new LegacyPreferencesImportController(
                    (proposed, current, token) => coordinator.ExecuteAsync(proposed, current, token),
                    (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.NotCommitted, [], DataTransferCategories.None)),
                    _ => Task.CompletedTask,
                    async () =>
                    {
                        var completion = new DataOperationCompletion(reservation, () => false);
                        await completion.CompleteAsync(() => Task.CompletedTask, () => Task.CompletedTask);
                    },
                    new LegacyImportConsumerReconciler(),
                    (_, _) => new LegacyImportConsumerAdapters(Snippets: async token =>
                    {
                        snippetHeld = reservation.IsHeld;
                        _ = await store.ListSnippetsAsync(token);
                        return LegacyImportReconciliationResult.Success("snippets");
                    })),
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));

            var running = workflow.RunPreviewAsync(
                _ =>
                {
                    prompts++;
                    if (prompts == 1)
                    {
                        var captured = session.Capture([
                            new(LegacyPreferenceId.RecordingShortcut, true, ConfirmDestinationConflict: true,
                                ConfirmRequiresNativeEnable: true, EnableGlobalShortcut: true, SelectedShortcutSource: "Alt+R")
                        ], true);
                        Assert.True(captured.IsValid);
                        session.SetFinalContentCategories(DataTransferCategories.Snippets);
                        confirmed = captured.Decisions;
                        return Task.FromResult<LegacyPreferencesImportDecisions?>(captured.Decisions);
                    }

                    Assert.Equal(2, prompts);
                    Assert.False(session.IsConsumed);
                    Assert.False(session.IsDisposed);
                    Assert.False(session.IsCandidateAvailable("Alt+R"));
                    Assert.Contains(session.Issues, issue => issue.Id == LegacyPreferenceId.RecordingShortcut &&
                        issue.Status == LegacyPreferenceStatus.Unavailable);
                    Assert.True(session.FinalContentCategories.HasFlag(DataTransferCategories.Snippets));
                    var rejected = session.Capture([
                        new(LegacyPreferenceId.RecordingShortcut, true, ConfirmDestinationConflict: true,
                            ConfirmRequiresNativeEnable: true, EnableGlobalShortcut: true, SelectedShortcutSource: "Alt+R")
                    ], true);
                    Assert.False(rejected.IsValid);
                    Assert.Contains(rejected.Issues, issue => issue.Status == LegacyPreferenceStatus.Unavailable);
                    var skipped = session.Capture([
                        new(LegacyPreferenceId.RecordingShortcut, false)
                    ], true);
                    Assert.True(skipped.IsValid);
                    session.SetFinalContentCategories(DataTransferCategories.Snippets);
                    confirmed = skipped.Decisions;
                    return Task.FromResult<LegacyPreferencesImportDecisions?>(skipped.Decisions);
                },
                (decisions, current) => Task.FromResult<RecordingShortcutSettings?>(prompts == 1 ? proposedShortcut : current),
                () => currentShortcut,
                _ => session.FinalContentCategories);

            var result = await running;
            Assert.Equal(LegacyImportWorkflowState.Completed, result.Presentation.State);
            Assert.Equal(2, prompts);
            Assert.Equal(1, saveAttempts);
            Assert.Equal(1, coreCalls);
            Assert.True(snippetHeld);
            Assert.False(reservation.IsHeld);
            Assert.Single(await store.ListSnippetsAsync());
            Assert.Equal("Ctrl+X", await store.GetSettingAsync(RecordingShortcutSettings.ChordKey));
            Assert.Equal("false", await store.GetSettingAsync(RecordingShortcutSettings.EnabledKey));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData("shortcut")]
    [InlineData("vocabulary")]
    [InlineData("grammar")]
    [InlineData("vad")]
    [InlineData("history")]
    [InlineData("snippets")]
    [InlineData("license")]
    public async Task CloseDuringEachTypedConsumerAwaitRetainsReservedOperation(string targetConsumer)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source);
            var paths = new AppPaths(Path.Combine(root, "native"));
            var store = new NativeStore(paths);
            await store.InitializeAsync();
            var editor = new VocabularyEditorState("General", "General");
            using var recorderGate = new SemaphoreSlim(1, 1);
            using var uiDataGate = new SemaphoreSlim(1, 1);
            DataOperationReservation? reservation = null;
            var coordinator = new VocabularyWriteCoordinator(uiDataGate, editor, () => false, () => reservation?.IsHeld == true);
            reservation = new DataOperationReservation(recorderGate,
                () => coordinator.FreezeForTransfer().GetAwaiter().GetResult(),
                coordinator.EndTransfer);
            using var reservationLifetime = reservation;
            Assert.True(reservation.TryBegin(() => true));
            Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));

            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                Categories = DataTransferCategories.AllUserContent
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.AllUserContent);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var terminal = false;
            var calls = new List<string>();
            var retained = 0;
            var normalRelease = 0;
            var normalPublication = 0;
            var executed = 0;
            var resolved = 0;

            async Task<LegacyImportReconciliationResult> ConsumerAsync(string name, CancellationToken token)
            {
                calls.Add(name);
                if (name == targetConsumer)
                {
                    entered.SetResult();
                    await proceed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                }
                return LegacyImportReconciliationResult.Success(name);
            }

            var workflow = new LegacyImportWorkflow(session,
                decisions => new LegacyPreferencesImportController(
                    (_, _, _) =>
                    {
                        executed++;
                        session.MarkConsumed();
                        return Task.FromResult(new LegacyImportExecutionResult(
                            LegacyImportExecutionStatus.OutcomeUncertain,
                            new LegacyPreferenceImportResult([], [], false, LegacyPreferencesCommitStatus.OutcomeUncertain)));
                    },
                    (_, _) =>
                    {
                        resolved++;
                        return Task.FromResult(new LegacyImportOutcomeResolution(
                            LegacyImportOutcomeResolutionStatus.Committed,
                            [
                                LegacyPreferenceId.RecordingShortcut,
                                LegacyPreferenceId.ActiveVocabularyProfile,
                                LegacyPreferenceId.GrammarLevel,
                                LegacyPreferenceId.VadEnabled,
                                LegacyPreferenceId.SavedLicense
                            ],
                            DataTransferCategories.AllUserContent));
                    },
                    _ => { retained++; return Task.CompletedTask; },
                    async () =>
                    {
                        var completion = new DataOperationCompletion(reservation, () => terminal);
                        if (await completion.CompleteAsync(() => Task.CompletedTask,
                            () => { normalPublication++; return Task.CompletedTask; }))
                            normalRelease++;
                    },
                    new LegacyImportConsumerReconciler(),
                    (_, _) => new LegacyImportConsumerAdapters(
                        Shortcut: token => ConsumerAsync("shortcut", token),
                        Vocabulary: token => ConsumerAsync("vocabulary", token),
                        Grammar: token => ConsumerAsync("grammar", token),
                        Vad: token => ConsumerAsync("vad", token),
                        History: token => ConsumerAsync("history", token),
                        Snippets: token => ConsumerAsync("snippets", token),
                        License: token => ConsumerAsync("license", token)),
                    isTerminal: () => terminal),
                _ => Task.FromResult(new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)));

            var running = workflow.RunPreviewAsync(
                _ => Task.FromResult<LegacyPreferencesImportDecisions?>(
                    new LegacyPreferencesImportDecisions(
                        [new(LegacyPreferenceId.ActiveVocabularyProfile, Import: false)], true)),
                (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ??
                    new RecordingShortcutSettings(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)),
                () => null,
                _ => DataTransferCategories.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, recorderGate.CurrentCount);
            Assert.True(reservation.IsHeld);
            Assert.True(editor.IsFrozenForTransfer);
            Assert.False(editor.TryBeginEntryWrite("draft", "replacement", out _, out _));

            terminal = true;
            proceed.SetResult();
            var result = await running;

            Assert.Equal(LegacyImportWorkflowState.Terminal, result.Presentation.State);
            Assert.True(result.Presentation.IsTerminal);
            Assert.False(result.Presentation.AdmissionReleased);
            Assert.False(result.Presentation.RetryAvailable);
            Assert.Equal(1, executed);
            Assert.Equal(1, resolved);
            Assert.Equal(new[] { "shortcut", "vocabulary", "grammar", "vad", "history", "snippets", "license" }
                .Take(Array.IndexOf(new[] { "shortcut", "vocabulary", "grammar", "vad", "history", "snippets", "license" }, targetConsumer) + 1), calls);
            Assert.Equal(1, retained);
            Assert.Equal(0, normalRelease);
            Assert.Equal(0, normalPublication);
            Assert.Equal(0, recorderGate.CurrentCount);
            Assert.True(reservation.IsHeld);
            Assert.True(editor.IsFrozenForTransfer);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReviewProjectionExcludesPendingChoicesButPreservesUnrelatedCandidateAndAcknowledgement()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source, "{\"hotkeys\":{\"record\":\"Alt+R\"},\"vocabulary\":{\"active_profile\":\"Sales\"}}");
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId>
                {
                    LegacyPreferenceId.ActiveVocabularyProfile,
                    LegacyPreferenceId.RecordingShortcut
                },
                Categories = DataTransferCategories.Vocabulary | DataTransferCategories.Snippets
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db",
                DataTransferCategories.Vocabulary | DataTransferCategories.Snippets,
                new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                DataTransferCategories.Vocabulary);
            session.Adopt(new LegacyPreferencesImportDecisions(
                [
                    new(LegacyPreferenceId.ActiveVocabularyProfile, true, ConfirmDestinationConflict: true),
                    new(LegacyPreferenceId.RecordingShortcut, true, SelectedShortcutSource: "Alt+R")
                ],
                historyPrivacyAcknowledged: true,
                finalContentCategories: DataTransferCategories.Vocabulary | DataTransferCategories.Snippets));
            session.SetIssues([new(LegacyPreferenceId.ActiveVocabularyProfile,
                LegacyPreferenceStatus.PendingEditConflict, "Vocabulary draft requires review.")]);

            session.PrepareForReview();

            Assert.False(session.Decisions!.ShouldImport(LegacyPreferenceId.ActiveVocabularyProfile));
            Assert.False(session.Decisions.ConfirmsConflict(LegacyPreferenceId.ActiveVocabularyProfile));
            Assert.True(session.Decisions.ShouldImport(LegacyPreferenceId.RecordingShortcut));
            Assert.Equal("Alt+R", session.Decisions.SelectedShortcutSource);
            Assert.True(session.Decisions.HistoryPrivacyAcknowledged);
            Assert.False(session.FinalContentCategories.HasFlag(DataTransferCategories.Vocabulary));
            Assert.True(session.FinalContentCategories.HasFlag(DataTransferCategories.Snippets));
            Assert.Contains(session.Issues, issue => issue.Id == LegacyPreferenceId.ActiveVocabularyProfile);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReviewProjectionKeepsContentConflictVisibleWithoutProfileItem()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source);
            var paths = new AppPaths(Path.Combine(root, "native"));
            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Categories = DataTransferCategories.Vocabulary
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db", DataTransferCategories.Vocabulary,
                pendingContentCategories: DataTransferCategories.Vocabulary);
            session.SetIssues([new(LegacyPreferenceId.Container, LegacyPreferenceStatus.PendingEditConflict,
                "Vocabulary content has a visible native draft and must be reconfirmed.")]);

            session.PrepareForReview();

            Assert.Equal(DataTransferCategories.None, session.FinalContentCategories);
            Assert.True(session.PendingContentCategories.HasFlag(DataTransferCategories.Vocabulary));
            Assert.Contains(session.Issues, issue => issue.Id == LegacyPreferenceId.Container &&
                issue.Status == LegacyPreferenceStatus.PendingEditConflict);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialVocabularyDraftImportsOnlySnippetsAndKeepsEditorDraftWhileReserved(bool lateDraft)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskWorkflowTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "legacy.db");
            await LegacyPreferencesImportAppFlowTests.CreateLegacyDatabaseAsync(source);
            await using (var db = new SqliteConnection($"Data Source={source}"))
            {
                await db.OpenAsync();
                await using var command = db.CreateCommand();
                command.CommandText = "INSERT INTO vocabulary VALUES (1,'Sales','legacy','replacement'); INSERT INTO snippets VALUES (1,'snippet','kept');";
                await command.ExecuteNonQueryAsync();
            }

            var paths = new AppPaths(Path.Combine(root, "native"));
            var store = new NativeStore(paths);
            await store.InitializeAsync();
            var nativeId = await store.AddVocabularyAsync("General", "draft", "value");
            await store.SetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey, "General");
            var nativeBefore = Assert.Single(await store.ListVocabularyAsync());
            var visibleSpoken = lateDraft ? "draft" : " draft";
            var visibleReplacement = lateDraft ? "value" : "updated value";
            var editor = new VocabularyEditorState("General", "General");
            editor.ApplyStartup(VocabularyEditorState.ResolveStartup([nativeBefore], "General"));
            editor.BeginEdit(nativeId, [nativeBefore]);
            var originalDraft = new VocabularyEditDraft(nativeId, nativeBefore.Profile, nativeBefore.Spoken, nativeBefore.Replacement, editor.EditorRevision);
            if (!lateDraft) Assert.True(VocabularyEditorState.IsVisibleDraftConflict(originalDraft, visibleSpoken, visibleReplacement));

            using var recorderGate = new SemaphoreSlim(1, 1);
            using var uiDataGate = new SemaphoreSlim(1, 1);
            DataOperationReservation? reservation = null;
            var coordinator = new VocabularyWriteCoordinator(uiDataGate, editor, () => false, () => reservation?.IsHeld == true);
            reservation = new DataOperationReservation(recorderGate,
                () => coordinator.FreezeForTransfer().GetAwaiter().GetResult(),
                coordinator.EndTransfer);
            using var reservationLifetime = reservation;
            Assert.True(reservation.TryBegin(() => true));
            Assert.False(editor.TryBeginEntryWrite(visibleSpoken, visibleReplacement, out _, out _));

            var transfer = new NativeDataTransfer(paths);
            await using var plan = await transfer.PrepareLegacyImportAsync(source, new LegacyPreferencesImportOptions
            {
                Selected = new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                Categories = DataTransferCategories.Vocabulary | DataTransferCategories.Snippets
            });
            using var session = new LegacyImportPreviewSession(plan, "legacy.db",
                DataTransferCategories.Vocabulary | DataTransferCategories.Snippets,
                lateDraft ? new HashSet<LegacyPreferenceId>() : new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile },
                lateDraft ? DataTransferCategories.None : DataTransferCategories.Vocabulary);
            var coreCalls = 0;
            var snippetConsumerHeld = false;
            var prompts = 0;
            var drainCalls = 0;
            var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drainRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workflow = new LegacyImportWorkflow(session,
                selected => new LegacyPreferencesImportController(
                    async (_, _, token) =>
                    {
                        coreCalls++;
                        session.MarkConsumed();
                        var imported = await transfer.CommitPreparedLegacyImportAsync(plan, selected, token);
                        return new LegacyImportExecutionResult(imported.Committed ? LegacyImportExecutionStatus.Committed : LegacyImportExecutionStatus.NotCommitted, imported);
                    },
                    (_, _) => Task.FromResult(new LegacyImportOutcomeResolution(LegacyImportOutcomeResolutionStatus.OutcomeUncertain, [], DataTransferCategories.None)),
                    _ => Task.CompletedTask,
                    async () =>
                    {
                        var completion = new DataOperationCompletion(reservation, () => false);
                        await completion.CompleteAsync(() => Task.CompletedTask, () => Task.CompletedTask);
                    },
                    new LegacyImportConsumerReconciler(),
                    (_, _) => new LegacyImportConsumerAdapters(Snippets: async token =>
                    {
                        snippetConsumerHeld = reservation.IsHeld;
                        _ = await store.ListSnippetsAsync(token);
                        return LegacyImportReconciliationResult.Success("snippets");
                    })),
                async _ =>
                {
                    var invocation = Interlocked.Increment(ref drainCalls);
                    if (lateDraft && invocation == 1)
                    {
                        drainEntered.SetResult();
                        await drainRelease.Task;
                    }
                    var conflict = VocabularyEditorState.IsVisibleDraftConflict(originalDraft, visibleSpoken, visibleReplacement);
                    return new LegacyImportDrainResult(LegacyImportDrainStatus.Clean)
                    {
                        PendingEditConflicts = conflict ? new HashSet<LegacyPreferenceId> { LegacyPreferenceId.ActiveVocabularyProfile } : new HashSet<LegacyPreferenceId>(),
                        PendingContentCategories = conflict ? DataTransferCategories.Vocabulary : DataTransferCategories.None
                    };
                });

            var running = workflow.RunPreviewAsync(
                _ =>
                {
                    prompts++;
                    if (lateDraft && prompts == 2)
                    {
                        Assert.Contains(LegacyPreferenceId.ActiveVocabularyProfile, session.PendingEditConflicts);
                        Assert.True(session.PendingContentCategories.HasFlag(DataTransferCategories.Vocabulary));
                        Assert.False(session.FinalContentCategories.HasFlag(DataTransferCategories.Vocabulary));
                        Assert.True(session.FinalContentCategories.HasFlag(DataTransferCategories.Snippets));
                        Assert.False(session.Decisions!.ShouldImport(LegacyPreferenceId.ActiveVocabularyProfile));
                        Assert.Contains(session.Issues, issue => issue.Status == LegacyPreferenceStatus.PendingEditConflict);
                        Assert.False(session.IsConsumed); Assert.False(session.IsDisposed);
                    }
                    var importProfile = lateDraft && prompts == 1;
                    if (!lateDraft)
                    {
                        Assert.True(VocabularyEditorState.IsVisibleDraftConflict(originalDraft, visibleSpoken, visibleReplacement));
                        Assert.False(session.FinalContentCategories.HasFlag(DataTransferCategories.Vocabulary));
                    }
                    var captured = session.Capture([new(LegacyPreferenceId.ActiveVocabularyProfile, Import: importProfile, ConfirmDestinationConflict: importProfile)], true);
                    Assert.True(captured.IsValid);
                    session.SetFinalContentCategories(lateDraft && prompts == 1
                        ? DataTransferCategories.Vocabulary | DataTransferCategories.Snippets
                        : DataTransferCategories.Snippets);
                    return Task.FromResult<LegacyPreferencesImportDecisions?>(captured.Decisions);
                },
                (_, current) => Task.FromResult<RecordingShortcutSettings?>(current ?? new(false, RecordingShortcutChord.Parse("Ctrl+Alt+Space"), RecordingShortcutMode.Toggle)),
                () => null,
                _ => session.FinalContentCategories);
            if (lateDraft)
            {
                await drainEntered.Task;
                Assert.Equal(0, coreCalls); Assert.True(reservation.IsHeld);
                Assert.False(editor.TryBeginEntryWrite(visibleSpoken, visibleReplacement, out _, out _));
                visibleSpoken = " draft"; visibleReplacement = "updated value";
                drainRelease.SetResult();
            }
            var result = await running;

            if (lateDraft)
            {
                Assert.Equal(1, coreCalls);
                Assert.Equal(2, drainCalls);
            }

            Assert.Equal(LegacyImportWorkflowState.Completed, result.Presentation.State);
            Assert.Equal(1, coreCalls);
            Assert.Equal(lateDraft ? 2 : 1, prompts);
            Assert.True(snippetConsumerHeld);
            Assert.False(reservation.IsHeld);
            Assert.Equal(nativeBefore, Assert.Single(await store.ListVocabularyAsync()));
            Assert.Equal("General", await store.GetSettingAsync(VocabularyEditorState.ActiveProfileSettingKey));
            Assert.Single(await store.ListSnippetsAsync());
            Assert.Equal(" draft", visibleSpoken);

            Assert.True(editor.TryBeginEntryWrite(visibleSpoken, visibleReplacement, out var ticket, out _));
            Assert.NotNull(ticket.EntryId);
            await coordinator.StartAsync(ticket,
                () => store.UpdateVocabularyAsync(new VocabularyEntry(ticket.EntryId!.Value, ticket.Profile, ticket.Spoken.Trim(), ticket.Replacement.Trim())),
                () => store.ListVocabularyAsync(),
                committed => editor.CompleteEntryWrite(ticket, true, committed.Refreshed),
                _ => editor.CompleteEntryWrite(ticket, false, false),
                () => editor.CompleteEntryWrite(ticket, false, false),
                () => { });
            var saved = Assert.Single(await store.ListVocabularyAsync(), item => item.Id == ticket.EntryId!.Value);
            Assert.Equal(ticket.Spoken.Trim(), saved.Spoken);
            Assert.Equal(ticket.Replacement.Trim(), saved.Replacement);
            Assert.Single(await store.ListSnippetsAsync());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
