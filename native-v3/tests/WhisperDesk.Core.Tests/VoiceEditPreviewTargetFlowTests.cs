#if DEBUG
using WhisperDesk_App;

namespace WhisperDesk.Core.Tests;

public sealed class VoiceEditPreviewTargetFlowTests
{
    private static readonly byte[] Engine = Enumerable.Repeat((byte)11, 20).ToArray();
    private static readonly byte[] Build = Enumerable.Repeat((byte)12, 32).ToArray();
    private static readonly byte[] ModelHash = Enumerable.Repeat((byte)13, 32).ToArray();
    private static readonly byte[] TemplateHash = Enumerable.Repeat((byte)14, 32).ToArray();

    [Fact]
    public async Task Exact_captured_source_and_settled_candidate_are_bound_to_apply()
    {
        var target = new FakeTarget("captured source");
        var flow = Flow(target);

        Assert.True(flow.HasTargetCapability);
        Assert.True(flow.CanStartTarget);
        Assert.Equal(VoiceEditTargetOutcome.Revoked, await flow.StartTargetAsync());
        Assert.Equal(VoiceEditTargetOutcome.Captured, await flow.CaptureSelectionAsync());
        Assert.Equal("captured source", flow.SelectedSource);
        Assert.False(flow.CanGenerate("different source", "fix"));
        Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedBusy,
            await flow.GenerateAsync("different source", "fix"));

        Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
            await flow.GenerateAsync("captured source", "fix"));
        Assert.True(flow.TryGetDisplay(out var display));
        Assert.True(flow.CanApply(display.Identity));
        Assert.False(flow.CanApply(display.Identity with { Revision = display.Identity.Revision + 1 }));

        Assert.Equal(VoiceEditTargetOutcome.Applied, await flow.ApplyAsync(display.Identity));
        Assert.Same(target.LastCapture, target.AppliedSelection);
        Assert.Equal("candidate:captured source", target.AppliedCandidate);
        Assert.True(flow.CanUndo);
        await flow.CloseAsync();
    }

    [Fact]
    public async Task Recapture_invalidates_preview_and_duplicate_mutation_clicks_are_rejected()
    {
        var target = new FakeTarget("first");
        var flow = Flow(target);
        await flow.StartTargetAsync();
        await flow.CaptureSelectionAsync();
        await flow.GenerateAsync("first", "fix");
        Assert.True(flow.TryGetDisplay(out var firstDisplay));

        flow.InvalidateInput();
        Assert.False(flow.TryGetDisplay(out _));
        Assert.True(flow.CanGenerate("first", "fix"));
        await flow.GenerateAsync("first", "fix");
        Assert.True(flow.TryGetDisplay(out firstDisplay));

        target.CaptureText = "second";
        Assert.Equal(VoiceEditTargetOutcome.Captured, await flow.CaptureSelectionAsync());
        Assert.False(flow.TryGetDisplay(out _));
        Assert.False(flow.CanApply(firstDisplay.Identity));
        Assert.Equal("second", flow.SelectedSource);

        await flow.GenerateAsync("second", "fix");
        Assert.True(flow.TryGetDisplay(out var secondDisplay));
        target.ApplyCompletion = Source<VoiceEditApplyResult>();
        var apply = flow.ApplyAsync(secondDisplay.Identity);
        await target.ApplyCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(VoiceEditTargetOutcome.Stale, await flow.ApplyAsync(secondDisplay.Identity));
        Assert.Equal(VoiceEditTargetOutcome.Stale, await flow.CaptureSelectionAsync());
        target.ApplyCompletion.SetResult(new VoiceEditApplyResult(
            VoiceEditTargetOutcome.Applied, new VoiceEditUndo(target.Owner, Token(2))));
        Assert.Equal(VoiceEditTargetOutcome.Applied, await apply);
        await flow.CloseAsync();
    }

    [Fact]
    public async Task Close_joins_late_apply_records_its_outcome_then_disposes_target()
    {
        var target = new FakeTarget("source") { ApplyCompletion = Source<VoiceEditApplyResult>() };
        var flow = Flow(target);
        await flow.StartTargetAsync();
        await flow.CaptureSelectionAsync();
        await flow.GenerateAsync("source", "fix");
        Assert.True(flow.TryGetDisplay(out var display));

        var apply = flow.ApplyAsync(display.Identity);
        await target.ApplyCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var close = flow.CloseAsync();
        Assert.False(close.IsCompleted);
        Assert.Equal(0, target.DisposeCount);

        target.ApplyCompletion.SetResult(new VoiceEditApplyResult(
            VoiceEditTargetOutcome.Applied, new VoiceEditUndo(target.Owner, Token(3))));
        Assert.Equal(VoiceEditTargetOutcome.Applied, await apply);
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(VoiceEditTargetOutcome.Applied, flow.LastTargetOutcome);
        Assert.Equal(1, target.DisposeCount);
        Assert.False(flow.CanUndo);
    }

    [Fact]
    public async Task Unknown_apply_keeps_copyable_candidate_but_removes_mutation_authority()
    {
        var target = new FakeTarget("source") { ApplyOutcome = VoiceEditTargetOutcome.OutcomeUnknown };
        var flow = Flow(target);
        await flow.StartTargetAsync();
        await flow.CaptureSelectionAsync();
        await flow.GenerateAsync("source", "fix");
        Assert.True(flow.TryGetDisplay(out var display));

        Assert.Equal(VoiceEditTargetOutcome.OutcomeUnknown, await flow.ApplyAsync(display.Identity));
        Assert.Equal(VoiceEditTargetOutcome.OutcomeUnknown, flow.LastTargetOutcome);
        Assert.False(flow.CanApply(display.Identity));
        Assert.False(flow.CanUndo);
        Assert.Equal(VoiceEditTargetOutcome.Stale, await flow.UndoAsync());
        Assert.False(flow.CanCaptureSelection);
        Assert.Equal(VoiceEditTargetOutcome.Stale, await flow.CaptureSelectionAsync());
        string? copied = null;
        Assert.True(flow.TryCopy(display.Identity, text => copied = text));
        Assert.Equal(display.Candidate, copied);
        Assert.Equal(VoiceEditTargetOutcome.Stale, await flow.ApplyAsync(display.Identity));
        Assert.Equal(1, target.ApplyCount);
        await flow.CloseAsync();
    }

    [Fact]
    public async Task Target_exit_revokes_selection_and_undo_authority()
    {
        var target = new FakeTarget("source");
        var flow = Flow(target);
        await flow.StartTargetAsync();
        await flow.CaptureSelectionAsync();
        await flow.GenerateAsync("source", "fix");
        Assert.True(flow.TryGetDisplay(out var display));
        Assert.Equal(VoiceEditTargetOutcome.Applied, await flow.ApplyAsync(display.Identity));
        Assert.True(flow.CanUndo);

        target.Exit();
        await SpinUntilAsync(() => !flow.CanUndo);
        Assert.Null(flow.SelectedSource);
        Assert.False(flow.CanApply(display.Identity));
        await flow.CloseAsync();
    }

    [Fact]
    public async Task Ordinary_constructor_is_inert_and_has_no_target_capability()
    {
        var provider = new FakeProvider();
        var flow = new VoiceEditPreviewFlow(provider, Model(), new FakeComposition());

        Assert.False(flow.HasTargetCapability);
        Assert.False(flow.CanStartTarget);
        Assert.False(flow.CanCaptureSelection);
        Assert.False(flow.CanUndo);
        Assert.Null(flow.SelectedSource);
        Assert.Equal(0, provider.CallCount);
        Assert.Equal(VoiceEditTargetOutcome.Stale, await flow.StartTargetAsync());
        Assert.Equal(0, provider.CallCount);
        await flow.CloseAsync();
    }

    [Fact]
    public async Task Close_waits_for_late_target_start_and_disposes_the_created_target_once()
    {
        var target = new FakeTarget("source");
        var factoryCompletion = Source<IVoiceEditPreviewTarget>();
        var factoryCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = new VoiceEditPreviewFlow(new FakeProvider(), Model(), new FakeComposition(), () =>
        {
            factoryCalled.TrySetResult();
            return factoryCompletion.Task;
        });

        var start = flow.StartTargetAsync();
        await factoryCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var close = flow.CloseAsync();
        Assert.False(close.IsCompleted);
        Assert.Equal(0, target.DisposeCount);

        factoryCompletion.SetResult(target);
        Assert.Equal(VoiceEditTargetOutcome.Revoked,
            await start.WaitAsync(TimeSpan.FromSeconds(5)));
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, target.DisposeCount);
        Assert.False(flow.CanStartTarget);
        Assert.False(flow.CanCaptureSelection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_capture_cannot_publish_selection_after_invalidation_or_close(bool closeFlow)
    {
        var target = new FakeTarget("late selection")
        {
            CaptureCompletion = Source<VoiceEditCaptureResult>()
        };
        var flow = Flow(target);
        await flow.StartTargetAsync();
        var capture = flow.CaptureSelectionAsync();
        await target.CaptureCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task? close = null;
        if (closeFlow)
        {
            close = flow.CloseAsync();
            Assert.False(close.IsCompleted);
        }
        else
        {
            flow.InvalidateInput();
        }

        var lateSelection = new VoiceEditSelection(target.Owner, Token(4), "late selection");
        target.CaptureCompletion.SetResult(new VoiceEditCaptureResult(
            VoiceEditTargetOutcome.Captured, lateSelection));
        Assert.Equal(VoiceEditTargetOutcome.Captured,
            await capture.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(flow.SelectedSource);
        Assert.False(flow.CanGenerate("late selection", "fix"));

        if (close is null) close = flow.CloseAsync();
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, target.DisposeCount);
    }

    private static VoiceEditPreviewFlow Flow(FakeTarget target)
    {
        var provider = new FakeProvider();
        return new VoiceEditPreviewFlow(provider, Model(), new FakeComposition(),
            () => Task.FromResult<IVoiceEditPreviewTarget>(target));
    }

    private static LocalEditModelSpec Model() => new(
        @"C:\models\fixture.gguf", 7, Convert.ToHexString(ModelHash).ToLowerInvariant(),
        LocalEditTemplateProfileId.SyntheticFixture);

    private static LocalEditResult Success(LocalEditRequest request)
    {
        var profile = new LocalEditProfile(Engine, Build, 7, ModelHash, TemplateHash,
            LocalEditTemplateProfileId.SyntheticFixture, ["<fixture-control>"], syntheticFixture: true);
        var evidence = LocalEditEvidence.Create(7, ModelHash, TemplateHash,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        return LocalEditResult.Completed(request.SessionId, request.AttemptId,
            LocalEditCandidate.Create("candidate:" + request.Source), evidence, profile);
    }

    private static byte[] Token(byte first) =>
        Enumerable.Range(first, 16).Select(value => checked((byte)value)).ToArray();

    private static TaskCompletionSource<T> Source<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task SpinUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Expected flow state was not reached.");
            await Task.Yield();
        }
    }

    private sealed class FakeProvider : ILocalEditProvider
    {
        private int _callCount;
        internal int CallCount => Volatile.Read(ref _callCount);
        public Task<LocalEditResult> GenerateAsync(LocalEditRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(Success(request));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeComposition : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTarget(string captureText) : IVoiceEditPreviewTarget
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Guid Owner { get; } = Guid.NewGuid();
        internal string CaptureText { get; set; } = captureText;
        internal TaskCompletionSource<VoiceEditCaptureResult>? CaptureCompletion { get; set; }
        internal TaskCompletionSource CaptureCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal VoiceEditSelection? LastCapture { get; private set; }
        internal VoiceEditSelection? AppliedSelection { get; private set; }
        internal string? AppliedCandidate { get; private set; }
        internal VoiceEditTargetOutcome ApplyOutcome { get; set; } = VoiceEditTargetOutcome.Applied;
        internal TaskCompletionSource<VoiceEditApplyResult>? ApplyCompletion { get; set; }
        internal TaskCompletionSource ApplyCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ApplyCount { get; private set; }
        internal int DisposeCount { get; private set; }
        public bool IsAvailable { get; private set; } = true;
        public Task Exited => _exited.Task;

        public Task<VoiceEditCaptureResult> CaptureAsync()
        {
            CaptureCalled.TrySetResult();
            if (CaptureCompletion is not null) return CaptureCompletion.Task;
            LastCapture = new VoiceEditSelection(Owner, Token(1), CaptureText);
            return Task.FromResult(new VoiceEditCaptureResult(VoiceEditTargetOutcome.Captured, LastCapture));
        }

        public Task<VoiceEditApplyResult> ApplyAsync(VoiceEditSelection selection, string candidate)
        {
            ApplyCount++;
            AppliedSelection = selection;
            AppliedCandidate = candidate;
            ApplyCalled.TrySetResult();
            return ApplyCompletion?.Task ?? Task.FromResult(ApplyOutcome == VoiceEditTargetOutcome.Applied
                ? new VoiceEditApplyResult(ApplyOutcome, new VoiceEditUndo(Owner, Token(2)))
                : new VoiceEditApplyResult(ApplyOutcome));
        }

        public Task<VoiceEditTargetOutcome> UndoAsync(VoiceEditUndo undo) =>
            Task.FromResult(VoiceEditTargetOutcome.Undone);

        public Task<VoiceEditTargetOutcome> RevokeAsync() =>
            Task.FromResult(VoiceEditTargetOutcome.Revoked);

        internal void Exit()
        {
            IsAvailable = false;
            _exited.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            Exit();
            return ValueTask.CompletedTask;
        }
    }
}
#endif
