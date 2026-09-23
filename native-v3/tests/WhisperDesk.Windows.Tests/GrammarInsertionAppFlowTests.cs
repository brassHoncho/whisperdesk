using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class GrammarInsertionAppFlowTests
{
    private static Dictionary<string, string?> OutputValues(string? value) => value is null ? [] : new() { [DictationOutputSettings.Key] = value };

    [Theory]
    [InlineData("manual-copy")]
    [InlineData("future-output")]
    public async Task ProductionAdmissionNeverStartsHelpersWithoutRecognizedSavedInsert(string? value)
    {
        var h = Harness(requireSavedOutputMode: true);
        h.Flow.LoadOutputSettings(OutputValues(value));
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        Assert.False(h.Flow.OutputInsertionReady);
        Assert.Empty(h.StartedKeys);
        Assert.Equal(0, h.Runtime.PrepareCalls);
        Assert.Equal(GrammarReconciliationState.Inactive, (await h.Flow.ReplaceInvocationKeyForReconciliationAsync(0x21)).State);
        Assert.Equal(GrammarReconciliationState.Inactive, (await h.Flow.PublishVocabularyForReconciliationAsync([])).State);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        Assert.Equal(value, h.Flow.OutputState.StoredValue);
        Assert.Empty(h.StartedKeys);
        await h.Flow.BeginShutdown();
    }

    [Fact]
    public async Task MissingOutputModeUsesAutomaticInsertionByDefault()
    {
        var h = Harness(requireSavedOutputMode: true);
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);

        Assert.True(h.Flow.OutputInsertionReady);
        Assert.Equal([0x20], h.StartedKeys);
        await h.Flow.BeginShutdown();
    }

    [Fact]
    public async Task SavedInsertActivatesOnlyShortcutCaptureAndCopyRetiresWithoutMutatingItsSnapshots()
    {
        var h = Harness(activation: false, requireSavedOutputMode: true);
        h.Flow.LoadOutputSettings(OutputValues("manual-copy"));
        await h.Flow.InitializeAsync(0x20);
        Assert.Equal(GrammarReconciliationState.Reconciled,
            (await h.Flow.PublishCommittedOutputSettingsAsync(OutputValues("insert-supported"), 0x21)).State);
        Assert.True(h.Flow.OutputInsertionReady);
        Assert.Equal([0x21], h.StartedKeys);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Button, "en"));
        var capture = Assert.IsType<GrammarCaptureAdmission>(h.Flow.BeginCapture(RecorderVadStartSource.Hold, "en"));
        var grammar = capture.Grammar;
        var policy = capture.Policy;
        Assert.Equal(GrammarReconciliationState.Inactive,
            (await h.Flow.PublishCommittedOutputSettingsAsync(OutputValues("manual-copy"), 0x21)).State);
        Assert.False(h.Flow.HasActiveCapture);
        Assert.Same(grammar, capture.Grammar);
        Assert.Same(policy, capture.Policy);
        Assert.False(h.Flow.OutputInsertionReady);
        Assert.Equal(1, h.Adapter.DisposeCalls);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        await h.Flow.BeginShutdown();
        Assert.Equal(1, h.Adapter.DisposeCalls);
    }

    [Fact]
    public async Task CommittedCopyDisablesImmediatelyAndCannotCancelRequiredRetirement()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = new BlockingLifetime(entered, release);
        var h = Harness(activation: false, requireSavedOutputMode: true, adapterLifetime: () => lifetime);
        h.Flow.LoadOutputSettings(OutputValues("insert-supported"));
        await h.Flow.InitializeAsync(0x20);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var publishing = h.Flow.PublishCommittedOutputSettingsAsync(OutputValues("manual-copy"), 0x20, cancelled.Token);
        await entered.Task;
        Assert.Equal(DictationOutputMode.SaveForCopy, h.Flow.OutputState.Settings.Mode);
        Assert.False(h.Flow.OutputInsertionReady);
        Assert.False(publishing.IsCompleted);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Hold, "en"));
        var shutdown = h.Flow.BeginShutdown();
        Assert.False(shutdown.IsCompleted);
        release.SetResult();
        await Task.WhenAll(publishing, shutdown);
        Assert.Equal(1, lifetime.DisposeCalls);
        Assert.Equal(1, h.Runtime.DisposeCalls);
    }

    [Fact]
    public async Task FailedCopyRetirementPreservesSavedChoiceBlocksReactivationAndReportsShutdownAttention()
    {
        var lifetime = new FailingLifetime();
        var h = Harness(activation: false, requireSavedOutputMode: true, adapterLifetime: () => lifetime);
        h.Flow.LoadOutputSettings(OutputValues("insert-supported"));
        await h.Flow.InitializeAsync(0x20);
        Assert.Equal(GrammarReconciliationState.Failed,
            (await h.Flow.PublishCommittedOutputSettingsAsync(OutputValues("manual-copy"), 0x20)).State);
        Assert.Equal(DictationOutputMode.SaveForCopy, h.Flow.OutputState.Settings.Mode);
        Assert.False(h.Flow.OutputInsertionReady);
        Assert.Equal(GrammarReconciliationState.Failed,
            (await h.Flow.PublishCommittedOutputSettingsAsync(OutputValues("insert-supported"), 0x20)).State);
        Assert.Single(h.StartedKeys);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Flow.BeginShutdown());
        Assert.Equal(1, lifetime.DisposeCalls);
        Assert.Equal(1, h.Runtime.DisposeCalls);
    }

    [Fact]
    public async Task CopyCommittedDuringInitializationRetiresLateEpochWithoutAdmittingCapture()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeRuntime();
        var adapter = new FakeAdapter("late", []);
        var flow = new GrammarInsertionAppFlow(TimeProvider.System, runtime,
            new FakePolisher(request => Task.FromResult(GrammarResult.Unchanged(request, request.GrammarDeadlineTimestamp - 1))),
            async (_, _) => { entered.SetResult(); await release.Task; return new GrammarInsertionAdapterEpoch(adapter, adapter); },
            grammarActivationEnabled: false, requireSavedOutputMode: true);
        flow.LoadOutputSettings(OutputValues("insert-supported"));
        var initializing = flow.InitializeAsync(0x20);
        await entered.Task;
        var publishing = flow.PublishCommittedOutputSettingsAsync(OutputValues("manual-copy"), 0x20);
        Assert.Equal(DictationOutputMode.SaveForCopy, flow.OutputState.Settings.Mode);
        Assert.Null(flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        release.SetResult();
        await Task.WhenAll(initializing, publishing);
        Assert.False(flow.OutputInsertionReady);
        Assert.Equal(1, adapter.DisposeCalls);
        await flow.BeginShutdown();
        Assert.Equal(1, adapter.DisposeCalls);
    }
    [Fact]
    public async Task EngineeringInsertionRequiresSavedGrammarOffLiveTargetAndShortcutWithoutHarperPreparation()
    {
        var available = true;
        var h = Harness(activation: false, engineeringTarget: () => available);
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        Assert.False(h.Flow.EngineeringGrammarOffReady);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        Assert.False(await h.Flow.ActivateEngineeringTargetAsync(0x20));
        await h.Flow.SaveSettingsAsync(new GrammarSettings(false, GrammarLevel.Medium, []), (_, _) => Task.CompletedTask);
        Assert.True(h.Flow.EngineeringGrammarOffReady);
        Assert.True(await h.Flow.ActivateEngineeringTargetAsync(0x20));
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Button, "en"));
        var capture = h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en");
        Assert.NotNull(capture);
        h.Flow.CancelUnboundCapture(capture!);
        available = false;
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Hold, "en"));
        Assert.Equal(0, h.Runtime.VerifyCalls);
        Assert.Equal(0, h.Runtime.PrepareCalls);
        await h.Flow.BeginShutdown();
    }

    [Fact]
    public async Task EnablingGrammarCancelsPendingControlledInsertion()
    {
        var h = Harness(activation: false, engineeringTarget: () => true);
        h.Flow.LoadSettings(new Dictionary<string, string?> { [GrammarSettingsCodec.EnabledKey] = "false" }, []);
        await h.Flow.InitializeAsync(0x20);
        Assert.NotNull(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        await h.Flow.SaveSettingsAsync(new GrammarSettings(true, GrammarLevel.Medium, []), (_, _) => Task.CompletedTask);
        Assert.False(h.Flow.HasActiveCapture);
        Assert.False(h.Flow.EngineeringGrammarOffReady);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        await h.Flow.BeginShutdown();
    }
    [Fact]
    public async Task CleanupInvalidDraftFailureCancellationAndCallerMutationAreContained()
    {
        var flow = Harness().Flow;
        var original = flow.CleanupState;
        var invalid = await flow.SaveCleanupSettingsAsync(new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "TRUE" }, (_, _) => throw new InvalidOperationException());
        Assert.Equal(CleanupAppSaveState.Failed, invalid.State);
        Assert.Same(original, flow.CleanupState);
        var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var draft = new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "false", [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"x.exe\":\"private\"}" };
        var cancelledResult = await flow.SaveCleanupSettingsAsync(draft, (_, _) => Task.CompletedTask, cancelled.Token);
        draft[CleanupSettingsCodec.PerAppInstructionsKey] = "mutated";
        Assert.Equal(CleanupAppSaveState.Cancelled, cancelledResult.State);
        Assert.Equal("private", cancelledResult.Draft.Settings.PerAppInstructions["x.exe"]);
        Assert.True(flow.CleanupState.Settings.Enabled);
    }

    [Fact]
    public async Task HeldCleanupSavePinsCurrentAdmissionAndDrainReloadWaitsForCommit()
    {
        var h = Harness();
        await h.Flow.InitializeAsync(0x20);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = h.Flow.SaveCleanupSettingsAsync(new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "false" }, async (_, _) => { entered.SetResult(); await release.Task; });
        await entered.Task;
        var first = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        Assert.True(first.Policy.Enabled);
        var draining = h.Flow.DrainPendingPublicationAsync();
        Assert.False(draining.IsCompleted);
        var reload = h.Flow.PublishCommittedCleanupSettingsAsync(new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "true", [CleanupSettingsCodec.SmartSpacingKey] = "false" });
        Assert.False(reload.IsCompleted);
        release.SetResult();
        Assert.Equal(CleanupAppSaveState.Saved, (await saving).State);
        await draining;
        Assert.Equal(CleanupPublishState.PublishedValid, (await reload).State);
        var second = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        Assert.True(second.Policy.Enabled);
        Assert.False(second.Policy.SmartSpacingEnabled);
    }

    [Fact]
    public async Task CleanupSaveFailureDoesNotTouchRuntimeAndCloseDuringPersistCannotPublish()
    {
        var h = Harness();
        await h.Flow.InitializeAsync(0x20);
        var failed = await h.Flow.SaveCleanupSettingsAsync(new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "false" }, (_, _) => Task.FromException(new IOException("no")));
        Assert.Equal(CleanupAppSaveState.Failed, failed.State);
        Assert.True(h.Flow.CleanupState.Settings.Enabled);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = h.Flow.SaveCleanupSettingsAsync(new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "false" }, async (_, _) => { entered.SetResult(); await release.Task; });
        await entered.Task;
        var shutdown = h.Flow.BeginShutdown();
        release.SetResult();
        Assert.Equal(CleanupAppSaveState.Cancelled, (await saving).State);
        await shutdown;
        Assert.True(h.Flow.CleanupState.Settings.Enabled);
    }

    [Fact]
    public async Task SuccessfulCleanupPersistPublishesEvenWhenCancellationRacesAfterSuccess()
    {
        var flow = Harness().Flow;
        using var cancellation = new CancellationTokenSource();
        var result = await flow.SaveCleanupSettingsAsync(
            new Dictionary<string, string?> { [CleanupSettingsCodec.EnabledKey] = "false" },
            (_, _) => { cancellation.Cancel(); return Task.CompletedTask; }, cancellation.Token);
        Assert.Equal(CleanupAppSaveState.Saved, result.State);
        Assert.False(flow.CleanupState.Settings.Enabled);
    }

    [Fact]
    public async Task CleanupLoadPublishesMalformedSafeStateAndCaptureRemainsAvailable()
    {
        var h = Harness();
        var loaded = h.Flow.LoadCleanupSettings(new Dictionary<string, string?>
        { [CleanupSettingsCodec.EnabledKey] = "TRUE" });
        Assert.False(loaded.IsValid);
        Assert.False(h.Flow.CleanupState.Settings.Enabled);
        await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en");
        Assert.NotNull(admission);
        Assert.False(admission!.Policy.Enabled);
        Assert.False(admission.Policy.SmartSpacingEnabled);
    }

    [Fact]
    public async Task ValidCleanupSaveWritesFourCanonicalValuesAndChangesNextAdmission()
    {
        var h = Harness();
        h.Flow.LoadCleanupSettings(new Dictionary<string, string?>());
        await h.Flow.InitializeAsync(0x20);
        IReadOnlyDictionary<string, string>? written = null;
        var result = await h.Flow.SaveCleanupSettingsAsync(new Dictionary<string, string?>
        {
            [CleanupSettingsCodec.EnabledKey] = "false",
            [CleanupSettingsCodec.SmartSpacingKey] = "true",
            [CleanupSettingsCodec.DisabledAppsKey] = "[\"notes.exe\"]",
            [CleanupSettingsCodec.PerAppInstructionsKey] = "{\"notes.exe\":\"  keep  \"}",
        }, (values, _) => { written = values; return Task.CompletedTask; });
        Assert.Equal(CleanupAppSaveState.Saved, result.State);
        Assert.Equal(4, written!.Count);
        Assert.Equal("  keep  ", h.Flow.CleanupState.Settings.PerAppInstructions["notes.exe"]);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        Assert.False(admission.Policy.Enabled);
        Assert.Contains(admission.Policy.Entries, entry => entry.Disabled);
    }

    [Fact]
    public async Task ConcurrentCleanupSavesSerializeAndPublishInAdmissionOrder()
    {
        var flow = Harness().Flow;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new List<string>();

        var first = flow.SaveCleanupSettingsAsync(
            new Dictionary<string, string?> { [CleanupSettingsCodec.EnabledKey] = "false" },
            async (values, _) =>
            {
                persisted.Add(values[CleanupSettingsCodec.EnabledKey]);
                firstEntered.SetResult();
                await releaseFirst.Task;
            });
        await firstEntered.Task;

        var second = flow.SaveCleanupSettingsAsync(
            new Dictionary<string, string?>
            {
                [CleanupSettingsCodec.EnabledKey] = "true",
                [CleanupSettingsCodec.SmartSpacingKey] = "false",
            },
            (values, _) =>
            {
                persisted.Add(values[CleanupSettingsCodec.EnabledKey]);
                secondEntered.SetResult();
                return Task.CompletedTask;
            });

        Assert.False(secondEntered.Task.IsCompleted);
        releaseFirst.SetResult();

        Assert.Equal(CleanupAppSaveState.Saved, (await first).State);
        Assert.Equal(CleanupAppSaveState.Saved, (await second).State);
        await secondEntered.Task;
        Assert.Equal(["false", "true"], persisted);
        Assert.True(flow.CleanupState.Settings.Enabled);
        Assert.False(flow.CleanupState.Settings.SmartSpacingEnabled);
    }

    [Fact]
    public async Task GrammarAndCleanupSavesSharePublicationOrder()
    {
        var flow = Harness().Flow;
        flow.LoadSettings(new Dictionary<string, string?>(), []);
        var grammarEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGrammar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new List<string>();

        var grammar = flow.SaveSettingsAsync(
            new GrammarSettings(false, GrammarLevel.High, ["first"]),
            async (values, _) =>
            {
                persisted.Add("grammar");
                grammarEntered.SetResult();
                await releaseGrammar.Task;
            });
        await grammarEntered.Task;

        var cleanup = flow.SaveCleanupSettingsAsync(
            new Dictionary<string, string?> { [CleanupSettingsCodec.EnabledKey] = "false" },
            (_, _) =>
            {
                persisted.Add("cleanup");
                cleanupEntered.SetResult();
                return Task.CompletedTask;
            });

        Assert.False(cleanupEntered.Task.IsCompleted);
        releaseGrammar.SetResult();
        Assert.Equal(GrammarAppSaveState.Saved, (await grammar).State);
        Assert.Equal(CleanupAppSaveState.Saved, (await cleanup).State);
        Assert.Equal(["grammar", "cleanup"], persisted);
        Assert.False(flow.CleanupState.Settings.Enabled);
        Assert.False(flow.Settings.Enabled);
    }

    [Fact]
    public void LoadKeepsDefaultsWarningsAndInvalidStoredBytesReviewable()
    {
        var flow = Harness().Flow;

        var missing = flow.LoadSettings(new Dictionary<string, string?>(), []);
        Assert.True(missing.IsValid);
        Assert.True(flow.Settings.Enabled);
        Assert.Equal(GrammarLevel.Medium, flow.Settings.Level);

        var unknown = flow.LoadSettings(new Dictionary<string, string?>
        {
            [GrammarSettingsCodec.LevelKey] = "future-level"
        }, []);
        Assert.True(unknown.IsValid);
        Assert.Equal(GrammarSettingsWarning.UnknownLevel, unknown.Warning);
        Assert.Equal("future-level", flow.StoredValues[GrammarSettingsCodec.LevelKey]);

        var invalidEnabled = flow.LoadSettings(new Dictionary<string, string?>
        {
            [GrammarSettingsCodec.EnabledKey] = "TRUE"
        }, []);
        Assert.False(invalidEnabled.IsValid);
        Assert.False(flow.SettingsValid);
        Assert.Equal("TRUE", flow.StoredValues[GrammarSettingsCodec.EnabledKey]);
        Assert.Equal(GrammarAppDisplay.Unavailable, flow.Status.Display);

        var invalidJson = flow.LoadSettings(new Dictionary<string, string?>
        {
            [GrammarSettingsCodec.CustomWordsKey] = "[broken"
        }, []);
        Assert.False(invalidJson.IsValid);
        Assert.Equal("[broken", flow.StoredValues[GrammarSettingsCodec.CustomWordsKey]);
    }

    [Fact]
    public async Task SavePublishesOnlyAfterAtomicPersistenceAndFailureKeepsPriorStateAndDraft()
    {
        var flow = Harness().Flow;
        flow.LoadSettings(new Dictionary<string, string?>(), []);
        var draft = new GrammarSettings(false, GrammarLevel.High, ["line one\r\nline two", ""]);

        var failed = await flow.SaveSettingsAsync(draft, (_, _) => Task.FromException(new IOException("disk full")));
        Assert.Equal(GrammarAppSaveState.Failed, failed.State);
        Assert.True(flow.Settings.Enabled);
        Assert.Equal(draft.Enabled, failed.Draft.Enabled);
        Assert.Equal(draft.Level, failed.Draft.Level);
        Assert.Equal(draft.CustomWords, failed.Draft.CustomWords);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyDictionary<string, string>? written = null;
        var saving = flow.SaveSettingsAsync(draft, async (values, _) =>
        {
            written = values;
            entered.SetResult();
            await release.Task;
        });
        await entered.Task;
        Assert.True(flow.Settings.Enabled);
        Assert.Equal("[\"line one\\r\\nline two\",\"\"]", written![GrammarSettingsCodec.CustomWordsKey]);

        release.SetResult();
        var saved = await saving;
        Assert.Equal(GrammarAppSaveState.Saved, saved.State);
        Assert.False(flow.Settings.Enabled);
        Assert.Equal(["line one\r\nline two", ""], flow.Settings.CustomWords);
    }

    [Fact]
    public async Task DictionaryInvalidDraftIsRejectedBeforePersistence()
    {
        var flow = Harness().Flow;
        flow.LoadSettings(new Dictionary<string, string?>(), []);
        var oversized = string.Join(' ', Enumerable.Range(0, GrammarDictionary.MaximumDistinctTokens + 1)
            .Select(static value => "word" + AlphaToken(value)));
        var writes = 0;

        var result = await flow.SaveSettingsAsync(new GrammarSettings(true, GrammarLevel.Medium, [oversized]), (_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        });

        Assert.Equal(GrammarAppSaveState.Failed, result.State);
        Assert.Equal(0, writes);
        Assert.Empty(flow.Settings.CustomWords);
    }

    [Fact]
    public void DictionaryInvalidStoredProjectionRemainsReviewableAndDoesNotBreakInitialization()
    {
        var flow = Harness().Flow;
        var published = flow.Dictionary;
        var oversized = string.Join(' ', Enumerable.Range(0, GrammarDictionary.MaximumDistinctTokens + 1)
            .Select(static value => "word" + AlphaToken(value)));
        var stored = GrammarSettingsCodec.Serialize(new GrammarSettings(true, GrammarLevel.High, [oversized]))
            .ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value, StringComparer.Ordinal);

        flow.LoadSettings(stored, []);

        Assert.False(flow.SettingsValid);
        Assert.Equal(oversized, Assert.Single(flow.Settings.CustomWords));
        Assert.Same(published, flow.Dictionary);
        Assert.Equal(GrammarAppDisplay.Unavailable, flow.Status.Display);
    }

    [Fact]
    public async Task InvalidVocabularyProjectionFailsClosedWithoutReplacingThePublishedDictionary()
    {
        var flow = Harness().Flow;
        flow.LoadSettings(new Dictionary<string, string?>(), []);
        var published = flow.Dictionary;
        var oversized = string.Join(' ', Enumerable.Range(0, GrammarDictionary.MaximumDistinctTokens + 1)
            .Select(static value => "word" + AlphaToken(value)));

        await flow.PublishVocabularyAsync([new VocabularyEntry(1, "general", "spoken", oversized)]);

        Assert.Same(published, flow.Dictionary);
        Assert.Equal(GrammarAppDisplay.Unavailable, flow.Status.Display);
        Assert.Contains("vocabulary", flow.Status.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DictionaryKeepsCustomRowsAndAllProfileFirstSeenOrder()
    {
        var flow = Harness().Flow;
        flow.LoadSettings(new Dictionary<string, string?>
        {
            [GrammarSettingsCodec.CustomWordsKey] = "[\"Custom First\",\"\"]"
        },
        [
            new VocabularyEntry(4, "second", "alpha", "Early Value"),
            new VocabularyEntry(8, "first", "beta", "Other Value"),
            new VocabularyEntry(9, "second", "alpha", "Later Value")
        ]);

        Assert.Equal(["Custom", "First", "Later", "Value", "Other"], flow.Dictionary.Words);
        Assert.Equal(["Custom First", ""], GrammarInsertionAppFlow.CopyRows(flow.Settings.CustomWords));
    }

    [Theory]
    [InlineData(RecorderVadStartSource.Button)]
    [InlineData(RecorderVadStartSource.Toggle)]
    [InlineData(RecorderVadStartSource.Hold)]
    public async Task EveryStartSourceCapturesPairedImmutableEnglishSnapshotBeforeRecorderStart(RecorderVadStartSource source)
    {
        var h = Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), [new VocabularyEntry(1, "general", "z", "Zorptech")]);
        await h.Flow.InitializeAsync(0x20);
        var order = new List<string>();
        h.Adapter.OnCapture = () => order.Add("capture");

        var admission = h.Flow.BeginCapture(source, "en");
        order.Add("recorder-start");

        Assert.NotNull(admission);
        Assert.Equal(source, admission!.Source);
        Assert.Equal(admission.Policy.SnapshotId, admission.Grammar.SnapshotId);
        Assert.Equal("en", admission.Grammar.Language);
        Assert.Equal(["Zorptech"], admission.Grammar.DictionaryWords);
        Assert.Equal(["capture", "recorder-start"], order);
    }

    [Fact]
    public async Task ExactRecordingBindsAndRepeatedSnapshotsOfferOnlyTheOriginalOnce()
    {
        var h = Harness(candidate: "Polished candidate");
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        var recording = Guid.NewGuid();
        Assert.True(h.Flow.BindRecording(admission, recording));
        await h.Adapter.CaptureEntered.Task;

        var snapshot = new RecorderSnapshot(recording, Guid.NewGuid(), SessionState.Completed, 10, FinalText: "Original final", HistorySaved: true);
        var first = h.Flow.ObserveRecorderSnapshot(snapshot);
        var repeated = h.Flow.ObserveRecorderSnapshot(snapshot with { Revision = 11 });
        await first;

        Assert.Same(first, repeated);
        Assert.Single(h.Polisher.Requests);
        Assert.Equal("Original final", h.Polisher.Requests.Single().OriginalText);
        Assert.Equal("Original final", h.Flow.OriginalFinal);
        Assert.Equal(GrammarAppDisplay.Applied, h.Flow.Status.Display);
        Assert.True(h.Flow.Status.InsertionConfirmed);
        Assert.Equal(DictationDeliveryState.Confirmed, h.Flow.Delivery!.State);
        Assert.Equal(snapshot.AttemptId, h.Flow.Delivery.AttemptId);
        Assert.Equal(admission.Ticket.OperationId, h.Flow.Delivery.OperationId);
    }

    [Fact]
    public async Task RetryRetainsTicketButNoSpeechAndFailedStartCancelIt()
    {
        var h = Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        var recording = Guid.NewGuid();
        Assert.True(h.Flow.BindRecording(admission, recording));

        await h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, Guid.NewGuid(), SessionState.Error, 2, CanRetry: true));
        Assert.True(h.Flow.HasActiveCapture);
        await h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, Guid.NewGuid(), SessionState.Completed, 3,
            CanRetry: true, CompletionReason: RecorderCompletionReason.NoSpeech));
        Assert.False(h.Flow.HasActiveCapture);

        var failed = h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en")!;
        h.Flow.CancelUnboundCapture(failed);
        Assert.False(h.Flow.HasActiveCapture);
    }

    [Fact]
    public async Task TerminalNonRetryableCaptureCancelsWhileActiveAndRetryableSnapshotsRetainAuthority()
    {
        var h = Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        var recording = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        Assert.True(h.Flow.BindRecording(admission, recording));
        var capture = new CaptureResult(recording, CaptureOutcome.Complete,
            new CaptureArtifact("synthetic.wav", 1, 2), 80, 80, true, null);

        await h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, attempt,
            SessionState.Recording, 2, Capture: capture, CanRetry: false));
        Assert.True(h.Flow.HasActiveCapture);
        await h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, attempt,
            SessionState.Error, 3, Capture: capture, CanRetry: true));
        Assert.True(h.Flow.HasActiveCapture);

        await h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, attempt,
            SessionState.Error, 4, Capture: capture, CanRetry: false));

        Assert.False(h.Flow.HasActiveCapture);
        Assert.Equal(GrammarAppDisplay.Unavailable, h.Flow.Status.Display);
    }

    [Fact]
    public async Task LateOldGenerationCannotOverwriteNewOperationStatus()
    {
        var delayed = new TaskCompletionSource<GrammarResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Harness(polish: request => hResult(request, delayed.Task));
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var old = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        var oldId = Guid.NewGuid();
        h.Flow.BindRecording(old, oldId);
        var oldWork = h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(oldId, Guid.NewGuid(), SessionState.Completed, 1, FinalText: "old"));
        await h.Polisher.Entered.Task;

        h.Flow.CancelActiveCapture("superseded");
        var current = h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en")!;
        var currentId = Guid.NewGuid();
        h.Flow.BindRecording(current, currentId, Guid.NewGuid());
        h.Flow.CancelActiveCapture("current cancelled");
        var currentStatus = h.Flow.Status;
        var currentDelivery = h.Flow.Delivery;
        delayed.SetResult(GrammarResult.Unchanged(h.Polisher.Requests[0], h.Polisher.Requests[0].GrammarDeadlineTimestamp - 1));
        await oldWork;

        Assert.Equal(currentStatus, h.Flow.Status);
        Assert.Equal(currentDelivery, h.Flow.Delivery);
    }

    [Fact]
    public async Task DeliveryStaysPendingAfterFinalPublicationUntilInsertionSettles()
    {
        var delayed = new TaskCompletionSource<GrammarResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Harness(polish: request => hResult(request, delayed.Task));
        await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en")!;
        var recording = Guid.NewGuid(); var attempt = Guid.NewGuid();
        Assert.True(h.Flow.BindRecording(admission, recording, attempt));
        var work = h.Flow.ObserveRecorderSnapshot(new(recording, attempt, SessionState.Completed, 1,
            FinalText: "hello", HistorySaved: false));
        await h.Polisher.Entered.Task;
        Assert.Equal(DictationDeliveryState.Pending, h.Flow.Delivery!.State);
        var request = h.Polisher.Requests.Single();
        delayed.SetResult(GrammarResult.Unchanged(request, request.GrammarDeadlineTimestamp - 1));
        await work;
        Assert.Equal(DictationDeliveryState.Confirmed, h.Flow.Delivery!.State);
        Assert.Equal(attempt, h.Flow.Delivery.AttemptId);
        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, h.Flow.LastInsertionDiagnostic?.Outcome);
        Assert.Equal(InsertionResultReason.Confirmed, h.Flow.LastInsertionDiagnostic?.Reason);
        await h.Flow.BeginShutdown();
        Assert.Null(h.Flow.LastInsertionDiagnostic);
    }

    [Fact]
    public async Task RetryAttemptCannotDeliverUsingPreviousAttemptsTarget()
    {
        var h = Harness(); await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en")!;
        var recording = Guid.NewGuid(); var attempt = Guid.NewGuid();
        Assert.True(h.Flow.BindRecording(admission, recording, attempt));
        await h.Flow.ObserveRecorderSnapshot(new(recording, Guid.NewGuid(), SessionState.Completed, 2, FinalText: "retry"));
        Assert.False(h.Flow.HasActiveCapture);
        Assert.Empty(h.Polisher.Requests);
        Assert.Equal(attempt, h.Flow.Delivery!.AttemptId);
        Assert.Equal(DictationDeliveryState.Cancelled, h.Flow.Delivery.State);
        await h.Flow.BeginShutdown();
    }

    [Fact]
    public async Task ManualCopyDispositionDoesNotFollowLaterSettingsChanges()
    {
        var h = Harness(requireSavedOutputMode: true);
        h.Flow.LoadOutputSettings(OutputValues("manual-copy"));
        var manual = h.Flow.IsManualCopyRecording(RecorderVadStartSource.Toggle);
        var snapshot = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Recording, 1);
        h.Flow.TrackRecordingWithoutInsertion(snapshot, manual);
        var delivery = h.Flow.Delivery;
        await h.Flow.PublishCommittedOutputSettingsAsync(OutputValues("insert-supported"), 0x20);
        Assert.Equal(delivery, h.Flow.Delivery);
        Assert.Equal(DictationDeliveryState.ManualCopy, delivery!.State);
        await h.Flow.BeginShutdown();
    }

    [Theory]
    [InlineData(GrammarOutcome.Bypassed, GrammarReason.Disabled, null, null, GrammarAppDisplay.Off)]
    [InlineData(GrammarOutcome.Bypassed, GrammarReason.Disabled, InsertionOutcome.ConfirmedByAdapterObservation, InsertionResultReason.Confirmed, GrammarAppDisplay.Off)]
    [InlineData(GrammarOutcome.Bypassed, GrammarReason.SettingsInvalid, null, null, GrammarAppDisplay.Unavailable)]
    [InlineData(GrammarOutcome.Bypassed, GrammarReason.SettingsInvalid, InsertionOutcome.ConfirmedByAdapterObservation, InsertionResultReason.Confirmed, GrammarAppDisplay.Unavailable)]
    [InlineData(GrammarOutcome.Bypassed, GrammarReason.NonEnglish, null, null, GrammarAppDisplay.Excluded)]
    [InlineData(GrammarOutcome.Bypassed, GrammarReason.NonEnglish, InsertionOutcome.ConfirmedByAdapterObservation, InsertionResultReason.Confirmed, GrammarAppDisplay.Excluded)]
    [InlineData(GrammarOutcome.Applied, GrammarReason.None, InsertionOutcome.SubmittedUnconfirmed, InsertionResultReason.ObservationUnconfirmed, GrammarAppDisplay.Applied)]
    [InlineData(GrammarOutcome.Unchanged, GrammarReason.None, InsertionOutcome.ConfirmedByAdapterObservation, InsertionResultReason.Confirmed, GrammarAppDisplay.Unchanged)]
    [InlineData(GrammarOutcome.FailedOpen, GrammarReason.BudgetExpired, null, null, GrammarAppDisplay.SkippedTimeLimit)]
    [InlineData(GrammarOutcome.FailedOpen, GrammarReason.BudgetExpired, InsertionOutcome.ConfirmedByAdapterObservation, InsertionResultReason.Confirmed, GrammarAppDisplay.SkippedTimeLimit)]
    [InlineData(GrammarOutcome.FailedOpen, GrammarReason.ProtocolInvalid, null, null, GrammarAppDisplay.Unavailable)]
    public void FiniteStatusMappingDistinguishesGrammarFromConfirmedInsertion(
        GrammarOutcome grammarOutcome, GrammarReason grammarReason, InsertionOutcome? insertionOutcome,
        InsertionResultReason? insertionReason, GrammarAppDisplay expected)
    {
        var status = GrammarInsertionAppFlow.MapStatus(grammarOutcome, grammarReason, insertionOutcome, insertionReason);

        Assert.Equal(expected, status.Display);
        Assert.Equal(insertionOutcome == InsertionOutcome.ConfirmedByAdapterObservation, status.InsertionConfirmed);
        if (grammarOutcome == GrammarOutcome.Applied && !status.InsertionConfirmed)
            Assert.Contains("not confirmed", status.Detail, StringComparison.OrdinalIgnoreCase);
        if (status.InsertionConfirmed)
            Assert.Contains("confirmed", status.Detail, StringComparison.OrdinalIgnoreCase);
        if (grammarReason == GrammarReason.SettingsInvalid)
            Assert.Contains("invalid", status.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuntimeFailureStillReportsConfirmedOriginalInsertionSeparately()
    {
        var status = GrammarInsertionAppFlow.MapStatus(
            GrammarOutcome.FailedOpen, GrammarReason.DictionaryNotReady,
            InsertionOutcome.ConfirmedByAdapterObservation, InsertionResultReason.Confirmed);

        Assert.Equal(GrammarAppDisplay.Unavailable, status.Display);
        Assert.True(status.InsertionConfirmed);
        Assert.Contains("original insertion was confirmed", status.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GateOffDoesNotVerifyOrPrepareWhileSyntheticGateUsesTheCompleteBranch()
    {
        var off = Harness(activation: false);
        off.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await off.Flow.InitializeAsync(0x20);
        Assert.Equal(0, off.Runtime.VerifyCalls);
        Assert.Equal(0, off.Runtime.PrepareCalls);

        var on = Harness(activation: true);
        on.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await on.Flow.InitializeAsync(0x20);
        Assert.Equal(1, on.Runtime.VerifyCalls);
        Assert.Equal(1, on.Runtime.PrepareCalls);
        Assert.Same(on.Flow.Dictionary, on.Runtime.Prepared.Single());
    }

    [Fact]
    public async Task NewDictionaryIsNotReadyUntilItsExactBlockedPreparationCompletes()
    {
        var runtime = new BlockingSecondPrepareRuntime();
        var polisher = new FakePolisher(request => Task.FromResult(GrammarResult.Unchanged(
            request, request.GrammarDeadlineTimestamp - 1, GrammarOutcome.FailedOpen, GrammarReason.DictionaryNotReady)));
        var adapter = new FakeAdapter("adapter", []);
        var flow = new GrammarInsertionAppFlow(TimeProvider.System, runtime, polisher,
            (_, _) => Task.FromResult<GrammarInsertionAdapterEpoch?>(new GrammarInsertionAdapterEpoch(adapter, adapter)), true, requireSavedOutputMode: false);
        flow.LoadSettings(new Dictionary<string, string?>(), []);
        await flow.InitializeAsync(0x20);
        Assert.Equal(GrammarAppDisplay.Ready, flow.Status.Display);
        var priorDictionary = flow.Dictionary;

        var saving = flow.SaveSettingsAsync(new GrammarSettings(true, GrammarLevel.High, ["WhisperDesk"]),
            (_, _) => Task.CompletedTask);
        await runtime.SecondPrepareEntered.Task;

        Assert.NotSame(priorDictionary, flow.Dictionary);
        Assert.Equal(GrammarAppDisplay.Unavailable, flow.Status.Display);
        var admission = flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        Assert.Equal(flow.Dictionary.Revision, admission.Grammar.DictionaryRevision);
        var recording = Guid.NewGuid();
        Assert.True(flow.BindRecording(admission, recording));
        var observed = await flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, Guid.NewGuid(),
            SessionState.Completed, 2, FinalText: "original"));
        Assert.Equal(GrammarAppDisplay.Unavailable, observed.Display);
        Assert.True(observed.InsertionConfirmed);

        runtime.ReleaseSecondPrepare.SetResult();
        Assert.Equal(GrammarAppSaveState.Saved, (await saving).State);
        Assert.Equal(GrammarAppDisplay.Ready, flow.Status.Display);
    }

    [Fact]
    public async Task KeyReplacementSettlesOldEpochAndModeOnlyChangeDoesNothing()
    {
        var events = new List<string>();
        var h = Harness(events: events);
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);

        Assert.False(await h.Flow.ReplaceInvocationKeyAsync(0x20));
        Assert.Single(h.StartedKeys);
        Assert.True(await h.Flow.ReplaceInvocationKeyAsync(0x41));

        Assert.Equal([0x20, 0x41], h.StartedKeys);
        Assert.True(events.IndexOf("adapter-0-disposed") < events.IndexOf("adapter-1-started"));
    }

    [Fact]
    public async Task ReconciliationApiDistinguishesInactiveAlreadyBoundAndFailedReplacement()
    {
        var inactive = Harness().Flow;
        inactive.LoadSettings(new Dictionary<string, string?>(), []);
        Assert.Equal(GrammarReconciliationState.Inactive,
            (await inactive.ReplaceInvocationKeyForReconciliationAsync(0x20)).State);

        var active = Harness(failSecondStart: true);
        active.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await active.Flow.InitializeAsync(0x20);
        Assert.Equal(GrammarReconciliationState.AlreadyBound,
            (await active.Flow.ReplaceInvocationKeyForReconciliationAsync(0x20)).State);
        Assert.Equal(GrammarReconciliationState.Failed,
            (await active.Flow.ReplaceInvocationKeyForReconciliationAsync(0x41)).State);
    }

    [Fact]
    public async Task FailedActiveReplacementStaysDegradedUntilTheInitializedConsumerRebinds()
    {
        var h = Harness(failStartsAfterInitialization: 2);
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);

        Assert.Equal(GrammarReconciliationState.Failed,
            (await h.Flow.ReplaceInvocationKeyForReconciliationAsync(0x41)).State);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Button, "en"));

        Assert.Equal(GrammarReconciliationState.Failed,
            (await h.Flow.ReplaceInvocationKeyForReconciliationAsync(0x41)).State);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Button, "en"));

        Assert.Equal(GrammarReconciliationState.Reconciled,
            (await h.Flow.ReplaceInvocationKeyForReconciliationAsync(0x41)).State);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en");
        Assert.NotNull(admission);
        h.Flow.CancelUnboundCapture(admission!);
        Assert.Equal([0x20, 0x41], h.StartedKeys);
    }

    [Fact]
    public async Task ReconciliationVocabularyPreparationFailureIsFiniteAndPreservesPriorDictionary()
    {
        var h = Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var prior = h.Flow.Dictionary;
        h.Runtime.NextPrepareStatus = new GrammarRuntimeStatus(
            GrammarRuntimeAvailability.Unavailable, GrammarReason.RuntimeUnavailable);

        var result = await h.Flow.PublishVocabularyForReconciliationAsync([
            new VocabularyEntry(9, "Imported", "spoken", "replacement")]);

        Assert.Equal(GrammarReconciliationState.Failed, result.State);
        Assert.Same(prior, h.Flow.Dictionary);
    }

    [Fact]
    public async Task ReconciliationVocabularyCancellationRestoresPriorDictionary()
    {
        var h = Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var prior = h.Flow.Dictionary;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runtime.PrepareOverride = async (_, token) =>
        {
            entered.SetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
            return new GrammarRuntimeStatus(GrammarRuntimeAvailability.Ready, GrammarReason.None);
        };
        using var cancellation = new CancellationTokenSource();
        var publishing = h.Flow.PublishVocabularyForReconciliationAsync(
            [new VocabularyEntry(9, "Imported", "spoken", "replacement")], cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        release.SetResult();

        var result = await publishing;
        Assert.Equal(GrammarReconciliationState.Failed, result.State);
        Assert.Same(prior, h.Flow.Dictionary);
    }

    [Fact]
    public async Task ReconciliationVocabularyExceptionRestoresPriorDictionary()
    {
        var h = Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var prior = h.Flow.Dictionary;
        h.Runtime.PrepareOverride = (_, _) => Task.FromException<GrammarRuntimeStatus>(new IOException("synthetic prepare failure"));

        var result = await h.Flow.PublishVocabularyForReconciliationAsync(
            [new VocabularyEntry(9, "Imported", "spoken", "replacement")]);

        Assert.Equal(GrammarReconciliationState.Failed, result.State);
        Assert.Same(prior, h.Flow.Dictionary);
    }

    [Fact]
    public async Task FailedReplacementIsUnavailableAndShutdownDisposesAdapterAndRuntimeExactlyOnce()
    {
        var h = Harness(failSecondStart: true);
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        Assert.False(await h.Flow.ReplaceInvocationKeyAsync(0x41));
        Assert.Equal(GrammarAppDisplay.Unavailable, h.Flow.Status.Display);

        var first = h.Flow.BeginShutdown();
        var second = h.Flow.BeginShutdown();
        Assert.Same(first, second);
        var cleanup = await first;
        Assert.Equal(1, h.Adapters[0].DisposeCalls);
        Assert.Equal(1, h.Runtime.DisposeCalls);
        Assert.Equal(GrammarRuntimeCleanupState.Complete, cleanup.State);
        Assert.Same(cleanup, h.Flow.CleanupReport);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Button, "en"));
    }

    [Fact]
    public async Task ShutdownConsumesIncompleteRuntimeReportWithoutChangingOriginalFinal()
    {
        var h = Harness();
        h.Runtime.DisposeReport = new(GrammarRuntimeCleanupState.Incomplete, 1);
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        var admission = h.Flow.BeginCapture(RecorderVadStartSource.Button, "en")!;
        var recording = Guid.NewGuid();
        Assert.True(h.Flow.BindRecording(admission, recording));
        await h.Flow.ObserveRecorderSnapshot(new RecorderSnapshot(recording, Guid.NewGuid(),
            SessionState.Completed, 1, FinalText: "Original final"));

        var first = h.Flow.BeginShutdown();
        var second = h.Flow.BeginShutdown();
        var cleanup = await first;

        Assert.Same(first, second);
        Assert.Same(cleanup, h.Flow.CleanupReport);
        Assert.Equal(GrammarRuntimeCleanupState.Incomplete, cleanup.State);
        Assert.Equal(1, cleanup.RetainedEpochCount);
        Assert.Equal(1, h.Runtime.DisposeCalls);
        Assert.Equal("Original final", h.Flow.OriginalFinal);
    }

    [Fact]
    public void ShutdownAttentionProjectionIsQuietWhenCompleteAndCombinesWithExactAudioCopy()
    {
        var complete = new GrammarRuntimeCleanupReport(GrammarRuntimeCleanupState.Complete, 0);
        var incomplete = new GrammarRuntimeCleanupReport(GrammarRuntimeCleanupState.Incomplete, 1);
        const string audio = "The exact existing local audio preservation message.";

        Assert.Null(GrammarInsertionAppFlow.ProjectShutdownAttention(complete, null));
        var audioOnly = Assert.IsType<GrammarShutdownAttention>(
            GrammarInsertionAppFlow.ProjectShutdownAttention(complete, audio));
        Assert.Equal("Local audio preserved", audioOnly.Title);
        Assert.Equal(audio, audioOnly.Message);

        var cleanupOnly = Assert.IsType<GrammarShutdownAttention>(
            GrammarInsertionAppFlow.ProjectShutdownAttention(incomplete, null));
        Assert.Equal("Local grammar cleanup needs attention", cleanupOnly.Title);
        Assert.Contains("still retained", cleanupOnly.Message, StringComparison.Ordinal);

        var combined = Assert.IsType<GrammarShutdownAttention>(
            GrammarInsertionAppFlow.ProjectShutdownAttention(incomplete, audio));
        Assert.Equal("Local audio preserved", combined.Title);
        Assert.StartsWith(audio, combined.Message, StringComparison.Ordinal);
        Assert.Contains("still retained", combined.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\", combined.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("epoch-", combined.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ShutdownWaitsForInFlightAdapterStartupAndDisposesItsExactEpoch()
    {
        var runtime = new FakeRuntime();
        var polisher = new FakePolisher(request => Task.FromResult(GrammarResult.Unchanged(request, request.GrammarDeadlineTimestamp - 1)));
        var startupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = new BlockingLifetime(disposeEntered, releaseDispose);
        var flow = new GrammarInsertionAppFlow(TimeProvider.System, runtime, polisher, async (_, _) =>
        {
            startupEntered.SetResult();
            await releaseStartup.Task;
            var adapter = new FakeAdapter("late", []);
            return new GrammarInsertionAdapterEpoch(adapter, lifetime);
        }, false, requireSavedOutputMode: false);
        flow.LoadSettings(new Dictionary<string, string?>(), []);
        var initialize = flow.InitializeAsync(0x20);
        await startupEntered.Task;

        var shutdown = flow.BeginShutdown();
        Assert.False(shutdown.IsCompleted);
        releaseStartup.SetResult();
        await disposeEntered.Task;
        Assert.False(shutdown.IsCompleted);
        releaseDispose.SetResult();
        await Task.WhenAll(initialize, shutdown);

        Assert.Equal(1, lifetime.DisposeCalls);
        Assert.Equal(1, runtime.DisposeCalls);
    }

    private static async Task<GrammarResult> hResult(GrammarRequest request, Task<GrammarResult> result) => await result;

    private static string AlphaToken(int value)
    {
        Span<char> token = stackalloc char[4];
        for (var index = token.Length - 1; index >= 0; index--) { token[index] = (char)('a' + value % 26); value /= 26; }
        return token.ToString();
    }

    private static TestHarness Harness(
        string? candidate = null,
        Func<GrammarRequest, Task<GrammarResult>>? polish = null,
        bool activation = true,
        List<string>? events = null,
        bool failSecondStart = false,
        int failStartsAfterInitialization = 0,
        Func<bool>? engineeringTarget = null,
        bool requireSavedOutputMode = false,
        Func<IAsyncDisposable>? adapterLifetime = null)
    {
        events ??= [];
        var runtime = new FakeRuntime();
        var polisher = new FakePolisher(polish ?? (request => Task.FromResult(candidate is null
            ? GrammarResult.Unchanged(request, request.GrammarDeadlineTimestamp - 1)
            : new GrammarResult(request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
                GrammarOutcome.Applied, GrammarReason.None, candidate, request.GrammarDeadlineTimestamp - 1))));
        var adapters = new List<FakeAdapter>();
        var keys = new List<int>();
        var flow = new GrammarInsertionAppFlow(
            TimeProvider.System,
            runtime,
            polisher,
            (key, _) =>
            {
                if (failSecondStart && adapters.Count == 1) throw new IOException("helper unavailable");
                if (adapters.Count > 0 && failStartsAfterInitialization > 0)
                {
                    failStartsAfterInitialization--;
                    throw new IOException("helper unavailable");
                }
                var adapter = new FakeAdapter($"adapter-{adapters.Count}", events);
                adapters.Add(adapter);
                keys.Add(key);
                events.Add($"adapter-{adapters.Count - 1}-started");
                return Task.FromResult<GrammarInsertionAdapterEpoch?>(new GrammarInsertionAdapterEpoch(adapter, adapterLifetime?.Invoke() ?? adapter));
            },
            activation, requireSavedOutputMode, engineeringTarget);
        return new(flow, runtime, polisher, adapters, keys, () => adapters[0]);
    }

    internal static GrammarInsertionAppFlow CreateReconciliationTestFlow(
        int failStartsAfterInitialization, out List<int> startedKeys)
    {
        var harness = Harness(failStartsAfterInitialization: failStartsAfterInitialization);
        startedKeys = harness.StartedKeys;
        return harness.Flow;
    }

    private sealed record TestHarness(
        GrammarInsertionAppFlow Flow,
        FakeRuntime Runtime,
        FakePolisher Polisher,
        List<FakeAdapter> Adapters,
        List<int> StartedKeys,
        Func<FakeAdapter> AdapterFactory)
    {
        public FakeAdapter Adapter => AdapterFactory();
    }

    private sealed class FakeRuntime : IGrammarRuntimeComposition
    {
        public int VerifyCalls { get; private set; }
        public int PrepareCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public GrammarRuntimeCleanupReport DisposeReport { get; set; } =
            new(GrammarRuntimeCleanupState.Complete, 0);
        public List<GrammarDictionarySnapshot> Prepared { get; } = [];
        public Func<GrammarDictionarySnapshot, CancellationToken, Task<GrammarRuntimeStatus>>? PrepareOverride { get; set; }
        public GrammarRuntimeStatus NextPrepareStatus { get; set; } =
            new(GrammarRuntimeAvailability.Ready, GrammarReason.None);
        public bool VerifyArtifact() { VerifyCalls++; return true; }
        public GrammarRuntimeStatus GetStatus() => new(GrammarRuntimeAvailability.Ready, GrammarReason.None);
        public GrammarRuntimeCleanupReport GetCleanupReport() => DisposeCalls == 0
            ? new(GrammarRuntimeCleanupState.NotRequested, 0)
            : DisposeReport;
        public Task<GrammarRuntimeStatus> PrepareAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken)
        {
            PrepareCalls++; Prepared.Add(dictionary);
            return PrepareOverride is { } prepare
                ? prepare(dictionary, cancellationToken)
                : Task.FromResult(NextPrepareStatus);
        }
        public ValueTask DisposeAsync() { DisposeCalls++; return ValueTask.CompletedTask; }
    }

    private sealed class BlockingSecondPrepareRuntime : IGrammarRuntimeComposition
    {
        private int _prepareCalls;
        public TaskCompletionSource SecondPrepareEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondPrepare { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool VerifyArtifact() => true;
        public GrammarRuntimeStatus GetStatus() => new(GrammarRuntimeAvailability.Ready, GrammarReason.None);
        public GrammarRuntimeCleanupReport GetCleanupReport() =>
            new(GrammarRuntimeCleanupState.Complete, 0);
        public async Task<GrammarRuntimeStatus> PrepareAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _prepareCalls) == 2)
            {
                SecondPrepareEntered.SetResult();
                await ReleaseSecondPrepare.Task.WaitAsync(cancellationToken);
            }
            return GetStatus();
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePolisher(Func<GrammarRequest, Task<GrammarResult>> result) : ILocalGrammarPolisher
    {
        public List<GrammarRequest> Requests { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<GrammarResult> PolishAsync(GrammarRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request); Entered.TrySetResult(); return result(request);
        }
    }

    private sealed class FakeAdapter(string name, List<string> events) : IInsertionAdapter, IAsyncDisposable
    {
        private static readonly Guid Epoch = Guid.NewGuid();
        public int DisposeCalls { get; private set; }
        public int CaptureCalls { get; private set; }
        public Action? OnCapture { get; set; }
        public TaskCompletionSource CaptureEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static InsertionReplyIdentity Identity(InsertionCall call) =>
            new(call.ProtocolVersion, call.OperationId, call.Generation, call.RequestId, Epoch);
        public Task<CaptureReply> CaptureOriginalAsync(InsertionCall call, CancellationToken ct)
        {
            CaptureCalls++; OnCapture?.Invoke(); CaptureEntered.TrySetResult();
            return Task.FromResult<CaptureReply>(new Captured(Identity(call), new TargetToken(Epoch, Guid.NewGuid())));
        }
        public Task<ContextReply> ReadContextOnceAsync(InsertionCall call, TargetToken target, InsertionPolicySnapshot snapshot, CancellationToken ct) =>
            Task.FromResult<ContextReply>(new ContextReady(Identity(call), new PreparationEvidenceToken(Epoch, Guid.NewGuid()),
                InsertionContextFacts.Unknown, new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None)));
        public Task<PrepareReply> PrepareAsync(InsertionCall call, PreparationEvidenceToken evidence, UnicodeInsertionBatch batch, CancellationToken ct) =>
            Task.FromResult<PrepareReply>(new Ready(Identity(call), new PreparedTargetToken(Epoch, Guid.NewGuid())));
        public Task<DispatchReply> DispatchOnceAsync(InsertionCall call, PreparedTargetToken target, UnicodeInsertionBatch batch, CancellationToken ct) =>
            Task.FromResult<DispatchReply>(new SubmissionCount(Identity(call), batch.Events.Count));
        public Task<ObservationReply> ObserveAsync(InsertionCall call, PreparedTargetToken target, CancellationToken ct) =>
            Task.FromResult<ObservationReply>(new ExactInsertedSpanObserved(Identity(call)));
        public ValueTask DisposeAsync() { DisposeCalls++; events.Add(name + "-disposed"); return ValueTask.CompletedTask; }
    }

    private sealed class BlockingLifetime(TaskCompletionSource entered, TaskCompletionSource release) : IAsyncDisposable
    {
        public int DisposeCalls { get; private set; }
        public async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            entered.TrySetResult();
            await release.Task;
        }
    }

    private sealed class FailingLifetime : IAsyncDisposable
    {
        public int DisposeCalls { get; private set; }
        public ValueTask DisposeAsync() { DisposeCalls++; return ValueTask.FromException(new IOException("Synthetic cleanup failure.")); }
    }
}
