using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class GrammarEngineeringActivationTests
{
    [Fact]
    public async Task GrammarCanBecomeReadyBeforeControlledAdapterExists()
    {
        await using var h = new Harness();
        h.AdapterAvailable = false;
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        Assert.True(h.Flow.EngineeringTargetStartReady);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        h.AdapterAvailable = true;
        Assert.True(await h.Flow.ActivateEngineeringTargetAsync(0x20));
        Assert.NotNull(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
    }

    [Fact]
    public async Task CapabilityStillRequiresExplicitSavedOnAndOnlyAdmitsLiveTargetShortcut()
    {
        await using var h = new Harness();
        h.Flow.LoadSettings(new Dictionary<string, string?>(), []);
        await h.Flow.InitializeAsync(0x20);
        Assert.False(h.Flow.EngineeringTargetStartReady);
        Assert.False(await h.Flow.ActivateEngineeringTargetAsync(0x20));
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        Assert.Equal(0, h.Runtime.VerifyCalls);
        Assert.Equal(0, h.Runtime.PrepareCalls);

        await h.Flow.SaveSettingsAsync(new(true, GrammarLevel.Medium, []), (_, _) => Task.CompletedTask);
        Assert.True(h.Flow.EngineeringTargetStartReady);
        Assert.False(h.Flow.EngineeringGrammarOffReady);
        Assert.True(await h.Flow.ActivateEngineeringTargetAsync(0x20));
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Button, "en"));
        Assert.NotNull(h.Flow.BeginCapture(RecorderVadStartSource.Hold, "en"));
        h.Flow.CancelActiveCapture("test");
        h.TargetAvailable = false;
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
    }

    [Fact]
    public async Task OldCapabilityCannotAdmitOnOrPrepareHarper()
    {
        await using var h = new Harness(activation: false);
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        Assert.False(h.Flow.EngineeringTargetStartReady);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        Assert.Equal(0, h.Runtime.VerifyCalls);
        Assert.Equal(0, h.Runtime.PrepareCalls);
        await h.Flow.SaveSettingsAsync(new(false, GrammarLevel.Medium, []), (_, _) => Task.CompletedTask);
        Assert.True(h.Flow.EngineeringGrammarOffReady);
        Assert.True(h.Flow.EngineeringTargetStartReady);
        Assert.NotNull(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnverifiedOrUnavailableHarperBlocksOnButOffRemainsUsable(bool verified)
    {
        await using var h = new Harness();
        h.Runtime.Verified = verified;
        h.Runtime.Availability = GrammarRuntimeAvailability.Unavailable;
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        Assert.False(h.Flow.EngineeringTargetStartReady);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        await h.Flow.SaveSettingsAsync(new(false, GrammarLevel.Medium, []), (_, _) => Task.CompletedTask);
        Assert.True(h.Flow.EngineeringTargetStartReady);
        Assert.NotNull(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
    }

    [Fact]
    public async Task NewDictionaryMustFinishPreparationBeforeNewOnCapture()
    {
        await using var h = new Harness();
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runtime.PrepareHook = async () => { entered.TrySetResult(); await release.Task; };
        var saving = h.Flow.SaveSettingsAsync(new(true, GrammarLevel.High, ["Flumox"]), (_, _) => Task.CompletedTask);
        await entered.Task;
        try
        {
            Assert.False(h.Flow.EngineeringTargetStartReady);
            Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
        }
        finally { release.TrySetResult(); }
        await saving;
        Assert.True(h.Flow.EngineeringTargetStartReady);
        Assert.Equal(GrammarLevel.High, h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en")!.Grammar.Level);
    }

    [Fact]
    public async Task PolishedCandidateDispatchesOnceAndOriginalRemainsAvailable()
    {
        await using var h = new Harness();
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        var recording = h.BeginBound();
        var snapshot = Final(recording);
        await h.Flow.ObserveRecorderSnapshot(snapshot);
        await h.Flow.ObserveRecorderSnapshot(snapshot with { Revision = 3 });
        Assert.Equal("The the cat.", h.Flow.OriginalFinal);
        Assert.Equal("The cat.", Assert.Single(h.Dispatched));
        Assert.Equal(GrammarAppDisplay.Applied, h.Flow.Status.Display);
        Assert.True(h.Flow.Status.InsertionConfirmed);
    }

    [Fact]
    public async Task RuntimeRetirementAfterCaptureFailsOpenButBlocksNextOnCapture()
    {
        await using var h = new Harness();
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        var recording = h.BeginBound();
        h.Runtime.Availability = GrammarRuntimeAvailability.Unavailable;
        Assert.False(h.Flow.EngineeringTargetStartReady);
        await h.Flow.ObserveRecorderSnapshot(Final(recording));
        Assert.Equal("The the cat.", Assert.Single(h.Dispatched));
        Assert.Equal("The the cat.", h.Flow.OriginalFinal);
        Assert.Equal(GrammarAppDisplay.Unavailable, h.Flow.Status.Display);
        Assert.True(h.Flow.Status.InsertionConfirmed);
        Assert.Null(h.Flow.BeginCapture(RecorderVadStartSource.Toggle, "en"));
    }

    [Fact]
    public async Task AdmittedGrammarSnapshotIsNotRewrittenByLaterCompatibleSave()
    {
        await using var h = new Harness();
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        var recording = h.BeginBound();
        await h.Flow.SaveSettingsAsync(new(true, GrammarLevel.High, ["Flumox"]), (_, _) => Task.CompletedTask);
        Assert.True(h.Flow.HasActiveCapture);
        await h.Flow.ObserveRecorderSnapshot(Final(recording));
        Assert.Equal(GrammarLevel.Medium, Assert.Single(h.Requests).Snapshot.Level);
        Assert.Empty(h.Requests[0].Snapshot.DictionaryWords);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrTargetExitBeforeFinalPreventsDispatch(bool targetExit)
    {
        await using var h = new Harness();
        h.LoadOn();
        await h.Flow.InitializeAsync(0x20);
        var recording = h.BeginBound();
        if (targetExit) h.TargetAvailable = false;
        else h.Flow.CancelActiveCapture("test cancellation");
        await h.Flow.ObserveRecorderSnapshot(Final(recording));
        Assert.Empty(h.Dispatched);
        Assert.Empty(h.Requests);
    }

    private static RecorderSnapshot Final(Guid recording) => new(recording, Guid.NewGuid(), SessionState.Completed, 2,
        FinalText: "The the cat.", HistorySaved: true);

    private sealed class Harness : IAsyncDisposable, ILocalGrammarPolisher
    {
        public Runtime Runtime { get; } = new();
        public bool TargetAvailable { get; set; } = true;
        public bool AdapterAvailable { get; set; } = true;
        public List<string> Dispatched { get; } = [];
        public List<GrammarRequest> Requests { get; } = [];
        public GrammarInsertionAppFlow Flow { get; }
        public Harness(bool activation = true)
        {
            Flow = new(TimeProvider.System, Runtime, this, (_, _) =>
            {
                if (!AdapterAvailable) return Task.FromResult<GrammarInsertionAdapterEpoch?>(null);
                var adapter = new Adapter(Dispatched);
                return Task.FromResult<GrammarInsertionAdapterEpoch?>(new(adapter, adapter));
            }, activation, requireSavedOutputMode: false, () => TargetAvailable);
        }
        public void LoadOn() => Flow.LoadSettings(new Dictionary<string, string?>
        { [GrammarSettingsCodec.EnabledKey] = "true" }, []);
        public Guid BeginBound()
        {
            var capture = Flow.BeginCapture(RecorderVadStartSource.Toggle, "en");
            Assert.NotNull(capture);
            var recording = Guid.NewGuid();
            Assert.True(Flow.BindRecording(capture!, recording));
            return recording;
        }
        public Task<GrammarResult> PolishAsync(GrammarRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var failed = Runtime.Availability != GrammarRuntimeAvailability.Ready;
            return Task.FromResult(failed
                ? GrammarResult.Unchanged(request, TimeProvider.System.GetTimestamp(), GrammarOutcome.FailedOpen, GrammarReason.RuntimeUnavailable)
                : new GrammarResult(request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
                    GrammarOutcome.Applied, GrammarReason.None, "The cat.", TimeProvider.System.GetTimestamp()));
        }
        public async ValueTask DisposeAsync() { await Flow.BeginShutdown(); }
    }

    private sealed class Runtime : IGrammarRuntimeComposition
    {
        public bool Verified { get; set; } = true;
        public GrammarRuntimeAvailability Availability { get; set; } = GrammarRuntimeAvailability.Ready;
        public int VerifyCalls { get; private set; }
        public int PrepareCalls { get; private set; }
        public Func<Task>? PrepareHook { get; set; }
        public bool VerifyArtifact() { VerifyCalls++; return Verified; }
        public GrammarRuntimeStatus GetStatus() => new(Availability,
            Availability == GrammarRuntimeAvailability.Ready ? GrammarReason.None : GrammarReason.RuntimeUnavailable);
        public async Task<GrammarRuntimeStatus> PrepareAsync(GrammarDictionarySnapshot dictionary, CancellationToken cancellationToken)
        {
            PrepareCalls++;
            if (PrepareHook is not null) await PrepareHook();
            return GetStatus();
        }
        public GrammarRuntimeCleanupReport GetCleanupReport() => new(GrammarRuntimeCleanupState.Complete, 0);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Adapter(List<string> dispatched) : IInsertionAdapter, IAsyncDisposable
    {
        private readonly Guid _epoch = Guid.NewGuid();
        private InsertionReplyIdentity Identity(InsertionCall call) =>
            new(call.ProtocolVersion, call.OperationId, call.Generation, call.RequestId, _epoch);
        public Task<CaptureReply> CaptureOriginalAsync(InsertionCall call, CancellationToken cancellationToken) =>
            Task.FromResult<CaptureReply>(new Captured(Identity(call), new TargetToken(_epoch, Guid.NewGuid())));
        public Task<ContextReply> ReadContextOnceAsync(InsertionCall call, TargetToken target, InsertionPolicySnapshot snapshot, CancellationToken cancellationToken) =>
            Task.FromResult<ContextReply>(new ContextReady(Identity(call), new PreparationEvidenceToken(_epoch, Guid.NewGuid()),
                InsertionContextFacts.Unknown, new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None)));
        public Task<PrepareReply> PrepareAsync(InsertionCall call, PreparationEvidenceToken evidence, UnicodeInsertionBatch batch, CancellationToken cancellationToken) =>
            Task.FromResult<PrepareReply>(new Ready(Identity(call), new PreparedTargetToken(_epoch, Guid.NewGuid())));
        public Task<DispatchReply> DispatchOnceAsync(InsertionCall call, PreparedTargetToken target, UnicodeInsertionBatch batch, CancellationToken cancellationToken)
        {
            dispatched.Add(batch.Text);
            return Task.FromResult<DispatchReply>(new SubmissionCount(Identity(call), batch.Events.Count));
        }
        public Task<ObservationReply> ObserveAsync(InsertionCall call, PreparedTargetToken target, CancellationToken cancellationToken) =>
            Task.FromResult<ObservationReply>(new ExactInsertedSpanObserved(Identity(call)));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
