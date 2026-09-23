#if DEBUG
using WhisperDesk_App;

namespace WhisperDesk.Core.Tests;

public sealed class VoiceEditPreviewFlowTests
{
    private static readonly byte[] Engine = Enumerable.Repeat((byte)1, 20).ToArray();
    private static readonly byte[] Build = Enumerable.Repeat((byte)2, 32).ToArray();
    private static readonly byte[] ModelHash = Enumerable.Repeat((byte)3, 32).ToArray();
    private static readonly byte[] TemplateHash = Enumerable.Repeat((byte)4, 32).ToArray();

    [Fact]
    public async Task Construction_is_inert_and_only_exact_settled_preview_can_be_copied()
    {
        const string source = "  Café 👋\r\n";
        const string instruction = "\tMake concise.  ";
        const string candidate = "  Café. 👋\n";
        LocalEditRequest? captured = null;
        var provider = new FakeProvider((request, _) =>
        {
            captured = request;
            return Task.FromResult(Success(request, candidate));
        });
        var composition = new FakeComposition();
        var flow = new VoiceEditPreviewFlow(provider, Model(), composition);
        var copied = new List<string>();

        Assert.Equal(0, provider.CallCount);
        Assert.False(flow.TryGetDisplay(out _));
        Assert.Empty(copied);

        var outcome = await flow.GenerateAsync(source, instruction);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady, outcome);
        Assert.NotNull(captured);
        Assert.Equal(source, captured.Source);
        Assert.Equal(instruction, captured.Instruction);
        Assert.False(flow.IsGenerationPending);
        Assert.True(flow.TryGetDisplay(out var display));
        Assert.Equal(candidate, display.Candidate);
        Assert.Empty(copied);

        var wrong = display.Identity with { Revision = display.Identity.Revision + 1 };
        Assert.False(flow.TryCopy(wrong, copied.Add));
        Assert.False(flow.TryCopy(display.Identity with { SessionId = Guid.NewGuid() }, copied.Add));
        Assert.False(flow.TryCopy(display.Identity with { AttemptId = Guid.NewGuid() }, copied.Add));
        Assert.Empty(copied);
        Assert.True(flow.TryCopy(display.Identity, copied.Add));
        Assert.Equal([candidate], copied);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
            await flow.GenerateAsync("new source", "new instruction"));
        Assert.True(flow.TryGetDisplay(out var replacement));
        Assert.NotEqual(display.Identity, replacement.Identity);
        Assert.False(flow.TryCopy(display.Identity, copied.Add));
        Assert.Equal([candidate], copied);

        await flow.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, composition.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Input_change_or_cancel_revokes_blocked_generation_and_stale_success_never_becomes_copyable(
        bool cancel)
    {
        var firstResult = NewSource<LocalEditResult>();
        LocalEditRequest? firstRequest = null;
        var provider = new FakeProvider((request, _) =>
        {
            firstRequest ??= request;
            return firstRequest == request
                ? firstResult.Task
                : Task.FromResult(Success(request, "current candidate"));
        });
        var flow = new VoiceEditPreviewFlow(provider, Model(), new FakeComposition());
        var first = flow.GenerateAsync("old source", "old instruction");
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel) flow.Cancel();
            else flow.InvalidateInput();
            Assert.False(flow.TryGetDisplay(out _));
            Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedBusy,
                await flow.GenerateAsync("new source", "new instruction"));

            firstResult.SetResult(Success(firstRequest!, "stale candidate"));
            Assert.Equal(VoiceEditPreviewGenerateOutcome.Cancelled,
                await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(flow.TryGetDisplay(out _));

            Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
                await flow.GenerateAsync("new source", "new instruction"));
            Assert.True(flow.TryGetDisplay(out var display));
            Assert.Equal("current candidate", display.Candidate);
        }
        finally
        {
            if (firstRequest is not null)
                firstResult.TrySetResult(LocalEditResult.Failure(firstRequest.SessionId, firstRequest.AttemptId,
                    LocalEditStatus.GenerationFailed));
            await ObserveAsync(flow.CloseAsync());
            await ObserveAsync(first);
        }
    }

    [Fact]
    public async Task Admitted_copy_runs_outside_flow_lock_and_reentrant_cancel_revokes_future_copy()
    {
        var provider = new FakeProvider((request, _) =>
            Task.FromResult(Success(request, "candidate")));
        var flow = new VoiceEditPreviewFlow(provider, Model(), new FakeComposition());
        await flow.GenerateAsync("source", "instruction");
        Assert.True(flow.TryGetDisplay(out var display));
        string? copied = null;

        var accepted = flow.TryCopy(display.Identity, text =>
        {
            flow.Cancel();
            copied = text;
        });

        Assert.True(accepted);
        Assert.Equal("candidate", copied);
        Assert.False(flow.TryGetDisplay(out _));
        Assert.False(flow.TryCopy(display.Identity, _ => throw new InvalidOperationException()));
        await flow.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Close_is_stable_starts_session_and_composition_retirement_and_tracks_blocked_generation()
    {
        var providerResult = NewSource<LocalEditResult>();
        var cancellationObserved = NewSource();
        LocalEditRequest? request = null;
        var provider = new FakeProvider(async (value, token) =>
        {
            request = value;
            using var registration = token.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(), cancellationObserved);
            return await providerResult.Task.ConfigureAwait(false);
        });
        var disposeCompletion = NewSource();
        var composition = new FakeComposition(() => new ValueTask(disposeCompletion.Task));
        var flow = new VoiceEditPreviewFlow(provider, Model(), composition);
        var generation = flow.GenerateAsync("source", "instruction");
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var close = flow.CloseAsync();

            Assert.Same(close, flow.CloseAsync());
            Assert.Equal(1, composition.DisposeCount);
            await composition.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(close.IsCompleted);
            Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedClosed,
                await flow.GenerateAsync("later", "later"));

            providerResult.SetResult(Success(request!, "stale"));
            disposeCompletion.SetResult();
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(VoiceEditPreviewGenerateOutcome.Cancelled,
                await generation.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(flow.TryGetDisplay(out _));
        }
        finally
        {
            if (request is not null)
                providerResult.TrySetResult(LocalEditResult.Failure(request.SessionId, request.AttemptId,
                    LocalEditStatus.GenerationFailed));
            disposeCompletion.TrySetResult();
            await ObserveAsync(generation);
            await ObserveAsync(flow.CloseAsync());
        }
    }

    [Fact]
    public async Task Synchronous_provider_and_disposal_failures_are_observed_by_stable_tasks()
    {
        var provider = new FakeProvider((_, _) => throw new SensitiveFailure("synthetic provider failure"));
        var composition = new FakeComposition(() => throw new SensitiveFailure("synthetic disposal failure"));
        var flow = new VoiceEditPreviewFlow(provider, Model(), composition);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed,
            await flow.GenerateAsync("source", "instruction"));
        Assert.False(flow.TryGetDisplay(out _));

        var close = flow.CloseAsync();
        await Assert.ThrowsAsync<SensitiveFailure>(() => close);
        Assert.Same(close, flow.CloseAsync());
        Assert.True(close.IsFaulted);
        Assert.Equal(1, composition.DisposeCount);
    }

    [Fact]
    public async Task Production_admission_uses_free_gate_only_before_reservation_and_rechecks_other_conditions_after_acquire()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var reciprocalConditionsAvailable = true;
        var admission = new VoiceEditPreviewAdmission(
            recorderGate,
            () => reciprocalConditionsAvailable);

        Assert.True(admission.IsAvailableBeforeAcquire());
        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate,
            lifetime,
            rightCtrlInitializationPending: false,
            admission,
            out var reservation));
        Assert.Equal(0, recorderGate.CurrentCount);
        Assert.True(admission.IsAvailableWhileReserved());

        reciprocalConditionsAvailable = false;
        Assert.False(admission.IsAvailableWhileReserved());

        await reservation.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, recorderGate.CurrentCount);
        await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Two_generate_presentations_during_blocked_request_keep_first_current_and_disable_generation()
    {
        var providerResult = NewSource<LocalEditResult>();
        LocalEditRequest? request = null;
        var provider = new FakeProvider((value, _) =>
        {
            request = value;
            return providerResult.Task;
        });
        var flow = new VoiceEditPreviewFlow(provider, Model(), new FakeComposition());
        Assert.True(flow.TryBeginGeneration("source", "instruction", out var firstPresentation));
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(flow.CanGenerate("source", "instruction"));

            Assert.False(flow.TryBeginGeneration("second source", "second instruction", out _));

            providerResult.SetResult(Success(request!, "first candidate"));
            Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
                await firstPresentation.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(flow.IsCurrent(firstPresentation));
            Assert.True(flow.TryGetDisplay(firstPresentation, out var display));
            Assert.Equal("first candidate", display.Candidate);
            Assert.True(flow.CanGenerate("source", "instruction"));
        }
        finally
        {
            if (request is not null)
                providerResult.TrySetResult(LocalEditResult.Failure(request.SessionId, request.AttemptId,
                    LocalEditStatus.GenerationFailed));
            await ObserveAsync(flow.CloseAsync());
        }
    }

    [Fact]
    public async Task Reservation_refuses_pending_right_ctrl_and_double_open_then_releases_once_after_show_and_flow_close()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        Assert.False(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: true, Admission(recorderGate), out _));
        Assert.Equal(1, recorderGate.CurrentCount);

        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out var reservation));
        Assert.Equal(0, recorderGate.CurrentCount);
        Assert.False(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out _));

        var provider = new FakeProvider((request, _) => Task.FromResult(Success(request, "candidate")));
        var composition = new FakeComposition();
        var setup = reservation.StartSetup(() => Task.FromResult(
            new VoiceEditPreviewFlow(provider, Model(), composition)));
        var showCompletion = NewSource();
        var show = reservation.StartShow(() => showCompletion.Task);
        var close = reservation.CloseAsync();
        try
        {
            Assert.False(close.IsCompleted);
            Assert.Equal(0, recorderGate.CurrentCount);
            showCompletion.SetResult();
            await show.WaitAsync(TimeSpan.FromSeconds(5));
            await setup.WaitAsync(TimeSpan.FromSeconds(5));
            await close.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, composition.DisposeCount);
            Assert.Equal(1, recorderGate.CurrentCount);
            Assert.True(reservation.SuccessfullyReleased);
            await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            showCompletion.TrySetResult();
            await ObserveAsync(show);
            await ObserveAsync(setup);
            await ObserveAsync(close);
        }
    }

    [Fact]
    public async Task Shutdown_during_late_setup_closes_returned_flow_before_releasing_reservation()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out var reservation));
        var setupCompletion = NewSource<VoiceEditPreviewFlow>();
        var setup = reservation.StartSetup(() => setupCompletion.Task);
        var close = reservation.CloseAsync();
        var composition = new FakeComposition();
        try
        {
            Assert.False(close.IsCompleted);
            Assert.Equal(0, recorderGate.CurrentCount);

            setupCompletion.SetResult(new VoiceEditPreviewFlow(
                new FakeProvider((request, _) => Task.FromResult(Success(request, "candidate"))),
                Model(), composition));

            await setup.WaitAsync(TimeSpan.FromSeconds(5));
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, composition.DisposeCount);
            Assert.Equal(1, recorderGate.CurrentCount);
        }
        finally
        {
            setupCompletion.TrySetException(new InvalidOperationException());
            await ObserveAsync(setup);
            await ObserveAsync(close);
        }
    }

    [Fact]
    public async Task Failed_composition_disposal_releases_lifetime_but_retains_gate_and_denies_reopen()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out var reservation));
        var composition = new FakeComposition(() =>
            ValueTask.FromException(new SensitiveFailure("synthetic disposal failure")));
        await reservation.StartSetup(() => Task.FromResult(new VoiceEditPreviewFlow(
            new FakeProvider((request, _) => Task.FromResult(Success(request, "candidate"))),
            Model(), composition)));
        await reservation.StartShow(static () => Task.CompletedTask);

        var close = reservation.CloseAsync();

        await Assert.ThrowsAsync<SensitiveFailure>(() => close);
        Assert.Equal(0, recorderGate.CurrentCount);
        Assert.False(reservation.SuccessfullyReleased);
        Assert.False(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out _));
        await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(close, reservation.CloseAsync());
    }

    [Fact]
    public async Task Reservation_waits_for_admitted_dialog_operation_before_releasing_recorder_gate()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out var reservation));
        await reservation.StartSetup(() => Task.FromResult(new VoiceEditPreviewFlow(
            new FakeProvider((request, _) => Task.FromResult(Success(request, "candidate"))),
            Model(), new FakeComposition())));
        var operation = reservation.Operations.Enter();
        Assert.NotNull(operation);
        var close = reservation.CloseAsync();
        try
        {
            Assert.False(close.IsCompleted);
            Assert.Equal(0, recorderGate.CurrentCount);
            operation.Dispose();
            operation = null;
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, recorderGate.CurrentCount);
        }
        finally
        {
            operation?.Dispose();
            await ObserveAsync(close);
        }
    }

    [Fact]
    public async Task Reentrant_close_during_synchronous_setup_failure_is_tracked_and_releases_empty_reservation()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out var reservation));
        Task? close = null;

        var setup = reservation.StartSetup(() =>
        {
            close = reservation.CloseAsync();
            throw new SensitiveFailure("synthetic setup failure");
        });

        await Assert.ThrowsAsync<SensitiveFailure>(() => setup);
        Assert.NotNull(close);
        await close!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, recorderGate.CurrentCount);
        Assert.True(reservation.SuccessfullyReleased);
        await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Admission_is_rechecked_after_gate_acquisition_and_failed_recheck_releases_everything()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var checks = 0;

        Assert.False(VoiceEditPreviewReservation.TryAcquire(
            recorderGate,
            lifetime,
            rightCtrlInitializationPending: false,
            Admission(recorderGate, () => Interlocked.Increment(ref checks) == 1),
            out _));

        Assert.Equal(2, checks);
        Assert.Equal(1, recorderGate.CurrentCount);
        await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Admission_exception_fails_closed_without_leaking_lifetime_or_recorder_gate(int throwingCheck)
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        var checks = 0;

        Assert.False(VoiceEditPreviewReservation.TryAcquire(
            recorderGate,
            lifetime,
            rightCtrlInitializationPending: false,
            Admission(recorderGate, () => Interlocked.Increment(ref checks) == throwingCheck
                ? throw new SensitiveFailure("synthetic admission failure")
                : true),
            out _));

        Assert.Equal(throwingCheck, checks);
        Assert.Equal(1, recorderGate.CurrentCount);
        await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Synchronous_show_failure_is_observed_but_successful_cleanup_releases_reservation()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        var lifetime = new TerminalOperations();
        Assert.True(VoiceEditPreviewReservation.TryAcquire(
            recorderGate, lifetime, rightCtrlInitializationPending: false, Admission(recorderGate), out var reservation));
        await reservation.StartSetup(() => Task.FromResult(new VoiceEditPreviewFlow(
            new FakeProvider((request, _) => Task.FromResult(Success(request, "candidate"))),
            Model(), new FakeComposition())));

        var show = reservation.StartShow(() => throw new SensitiveFailure("synthetic show failure"));
        await Assert.ThrowsAsync<SensitiveFailure>(() => show);
        await reservation.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, recorderGate.CurrentCount);
        Assert.True(reservation.SuccessfullyReleased);
        await lifetime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Concurrent_close_returns_one_cancelled_task_and_cancelled_disposal_is_not_retirement()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var composition = new FakeComposition(() =>
            new ValueTask(Task.FromCanceled(cancellation.Token)));
        var flow = new VoiceEditPreviewFlow(
            new FakeProvider((request, _) => Task.FromResult(Success(request, "candidate"))),
            Model(), composition);
        var returned = new Task[8];

        await Task.WhenAll(Enumerable.Range(0, returned.Length).Select(index => Task.Run(() =>
        {
            returned[index] = flow.CloseAsync();
        })));

        Assert.All(returned, task => Assert.Same(returned[0], task));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => returned[0]);
        Assert.True(returned[0].IsCanceled);
        Assert.Equal(1, composition.DisposeCount);
        Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedClosed,
            await flow.GenerateAsync("source", "instruction"));
    }

    private static VoiceEditPreviewAdmission Admission(
        SemaphoreSlim recorderGate,
        Func<bool>? reciprocalConditionsAvailable = null) =>
        new(recorderGate, reciprocalConditionsAvailable ?? (static () => true));

    private static LocalEditModelSpec Model() => new(
        @"C:\models\fixture.gguf", 7, Convert.ToHexString(ModelHash).ToLowerInvariant(),
        LocalEditTemplateProfileId.SyntheticFixture);

    private static LocalEditResult Success(LocalEditRequest request, string text)
    {
        var profile = new LocalEditProfile(Engine, Build, 7, ModelHash, TemplateHash,
            LocalEditTemplateProfileId.SyntheticFixture, ["<fixture-control>"], syntheticFixture: true);
        var candidate = LocalEditCandidate.Create(text);
        var evidence = LocalEditEvidence.Create(7, ModelHash, TemplateHash,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        return LocalEditResult.Completed(request.SessionId, request.AttemptId, candidate, evidence, profile);
    }

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewSource<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task ObserveAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { }
    }

    private sealed class SensitiveFailure(string message) : Exception(message);

    private sealed class FakeProvider(
        Func<LocalEditRequest, CancellationToken, Task<LocalEditResult>> generate) : ILocalEditProvider
    {
        private int _callCount;
        internal int CallCount => Volatile.Read(ref _callCount);
        internal TaskCompletionSource Called { get; } = NewSource();

        public Task<LocalEditResult> GenerateAsync(LocalEditRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Called.TrySetResult();
            return generate(request, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeComposition(Func<ValueTask>? dispose = null) : IAsyncDisposable
    {
        internal int DisposeCount { get; private set; }
        internal TaskCompletionSource DisposeStarted { get; } = NewSource();

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            DisposeStarted.TrySetResult();
            return dispose?.Invoke() ?? ValueTask.CompletedTask;
        }
    }
}
#endif
