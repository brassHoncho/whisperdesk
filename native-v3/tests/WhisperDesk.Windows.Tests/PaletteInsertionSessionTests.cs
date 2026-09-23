using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class PaletteInsertionSessionTests
{
    private static readonly ExpectedInsertionTarget Target = new(1, 2, 3, 4, 5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppliesOriginalTextOnceWithoutCleanupAndPreservesObservationTruth(bool confirm)
    {
        var adapter = new Adapter { Confirm = confirm };
        await using var owner = Create(adapter);
        Assert.True(await owner.CaptureAsync(Target, [86]));
        const string text = "  exact Text 😀  ";
        var result = Assert.IsType<InsertionOfferAdmitted>(await owner.ApplyOnceAsync(text));
        Assert.Equal(text, adapter.Submitted);
        Assert.Equal(text, result.Result.FinalText);
        Assert.Equal(1, adapter.Dispatches);
        Assert.False(owner.Ready);
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.ApplyOnceAsync("second"));
        Assert.Equal(confirm ? InsertionOutcome.ConfirmedByAdapterObservation : InsertionOutcome.SubmittedUnconfirmed, result.Result.Outcome);
        Assert.Contains(confirm ? "Applied" : "Check your app", PaletteInsertionSession.Describe(result));
    }

    [Fact]
    public async Task DismissalDuringStartupAwaitsAndRetiresReturnedOwner()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter();
        var owner = new PaletteInsertionSession(async (target, keys, _) =>
        {
            Assert.Equal(Target, target);
            Assert.Equal(new ushort[] { 86 }, keys);
            entered.SetResult(); await release.Task;
            return new(adapter, adapter);
        }, TimeProvider.System);
        var capture = owner.CaptureAsync(Target, [86]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var close = owner.DisposeAsync().AsTask();
        Assert.False(close.IsCompleted);
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, adapter.Captures);
        Assert.Equal(1, adapter.Disposals);
        Assert.False(owner.Ready);
    }

    [Fact]
    public async Task FailedStartupCleanupRemainsOwnedAndCannotRestartOrDisposeTwice()
    {
        var adapter = new Adapter { FailCleanup = true };
        var starts = 0;
        var owner = new PaletteInsertionSession((_, _, _) =>
        {
            starts++;
            throw new PaletteInsertionStartupException(new(adapter, adapter), new IOException("startup cleanup"));
        }, TimeProvider.System);
        await Assert.ThrowsAsync<PaletteInsertionStartupException>(() => owner.CaptureAsync(Target, []));
        await Assert.ThrowsAsync<IOException>(() => owner.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<IOException>(() => owner.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<PaletteInsertionStartupException>(() => owner.CaptureAsync(Target, []));
        Assert.Equal(1, starts);
        Assert.Equal(1, adapter.Disposals);
    }

    [Fact]
    public async Task DismissalAfterCapturePreventsAnySubmission()
    {
        var adapter = new Adapter();
        await using var owner = Create(adapter);
        Assert.True(await owner.CaptureAsync(Target, []));
        owner.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.ApplyOnceAsync("late"));
        Assert.Equal(0, adapter.Dispatches);
    }

    private static PaletteInsertionSession Create(Adapter adapter) => new((_, _, _) =>
        Task.FromResult(new PaletteInsertionResources(adapter, adapter)), TimeProvider.System);

    private sealed class Adapter : IInsertionAdapter, IAsyncDisposable
    {
        private readonly Guid _epoch = Guid.NewGuid();
        internal bool Confirm = true, FailCleanup;
        internal int Captures, Dispatches, Disposals;
        internal string? Submitted;
        private InsertionReplyIdentity Identity(InsertionCall call) => new(call.ProtocolVersion, call.OperationId, call.Generation, call.RequestId, _epoch);
        public Task<CaptureReply> CaptureOriginalAsync(InsertionCall call, CancellationToken ct)
        { Captures++; return Task.FromResult<CaptureReply>(new Captured(Identity(call), new(_epoch, Guid.NewGuid()))); }
        public Task<ContextReply> ReadContextOnceAsync(InsertionCall call, TargetToken target, InsertionPolicySnapshot snapshot, CancellationToken ct)
        {
            Assert.False(snapshot.Enabled); Assert.False(snapshot.SmartSpacingEnabled);
            return Task.FromResult<ContextReply>(new ContextReady(Identity(call), new(_epoch, Guid.NewGuid()), InsertionContextFacts.Unknown,
                new(snapshot.SnapshotId, snapshot.RulesRevision, 0, InsertionCleanupCategory.Unknown, CleanupMode.Dictation, ExactTextReason.GlobalDisabled)));
        }
        public Task<PrepareReply> PrepareAsync(InsertionCall call, PreparationEvidenceToken evidence, UnicodeInsertionBatch batch, CancellationToken ct)
            => Task.FromResult<PrepareReply>(new Ready(Identity(call), new(_epoch, Guid.NewGuid())));
        public Task<DispatchReply> DispatchOnceAsync(InsertionCall call, PreparedTargetToken target, UnicodeInsertionBatch batch, CancellationToken ct)
        { Dispatches++; Submitted = batch.Text; return Task.FromResult<DispatchReply>(new TargetedMutationAttempted(Identity(call))); }
        public Task<ObservationReply> ObserveAsync(InsertionCall call, PreparedTargetToken target, CancellationToken ct)
            => Task.FromResult<ObservationReply>(Confirm ? new ExactInsertedSpanObserved(Identity(call)) : new ObservationUnconfirmed(Identity(call), InsertionRefusalReason.ObservationUnavailable));
        public ValueTask DisposeAsync()
        { Disposals++; return FailCleanup ? ValueTask.FromException(new IOException("cleanup")) : ValueTask.CompletedTask; }
    }
}
