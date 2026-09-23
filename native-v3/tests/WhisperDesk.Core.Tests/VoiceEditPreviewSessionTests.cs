using System.Reflection;

namespace WhisperDesk.Core.Tests;

public sealed class VoiceEditPreviewSessionTests
{
    private static readonly byte[] Engine = Enumerable.Repeat((byte)1, 20).ToArray();
    private static readonly byte[] Build = Enumerable.Repeat((byte)2, 32).ToArray();
    private static readonly byte[] ModelHash = Enumerable.Repeat((byte)3, 32).ToArray();
    private static readonly byte[] TemplateHash = Enumerable.Repeat((byte)4, 32).ToArray();
    private static readonly string ModelHex = Convert.ToHexString(ModelHash).ToLowerInvariant();

    [Fact]
    public async Task Successful_generation_preserves_exact_separate_text_and_publishes_only_snapshot()
    {
        const string source = "  Café 👋\r\n";
        const string instruction = "\tMake concise.  ";
        const string candidate = "  Café. 👋\n";
        LocalEditRequest? captured = null;
        var provider = new FakeProvider((request, _) =>
        {
            captured = request;
            return Task.FromResult(Success(request.SessionId, request.AttemptId, candidate));
        });
        var model = Model();
        var session = new VoiceEditPreviewSession(provider, model);

        var outcome = await session.GenerateAsync(source, instruction);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady, outcome);
        Assert.NotNull(captured);
        Assert.Equal(source, captured.Source);
        Assert.Equal(instruction, captured.Instruction);
        Assert.Same(model, captured.Model);
        Assert.Equal(session.SessionId, captured.SessionId);
        Assert.NotEqual(Guid.Empty, captured.AttemptId);
        var snapshot = session.Snapshot;
        Assert.Equal(VoiceEditPreviewState.PreviewReady, snapshot.State);
        Assert.Equal(session.SessionId, snapshot.SessionId);
        Assert.Equal(captured.AttemptId, snapshot.AttemptId);
        Assert.Equal(source, snapshot.Source);
        Assert.Equal(instruction, snapshot.Instruction);
        Assert.Equal(candidate, snapshot.Candidate);
        Assert.Equal(VoiceEditPreviewFailureReason.None, snapshot.FailureReason);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Mismatched_result_identity_fails_closed(bool wrongSession, bool wrongAttempt)
    {
        var provider = new FakeProvider((request, _) => Task.FromResult(Success(
            wrongSession ? Guid.NewGuid() : request.SessionId,
            wrongAttempt ? Guid.NewGuid() : request.AttemptId, "candidate")));
        var session = CreateSession(provider);

        var outcome = await session.GenerateAsync("source", "instruction");

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed, outcome);
        AssertFailedWithoutText(session.Snapshot, VoiceEditPreviewFailureReason.ProviderFailure);
    }

    [Theory]
    [InlineData(LocalEditStatus.Busy)]
    [InlineData(LocalEditStatus.CleanupUnconfirmed)]
    [InlineData(LocalEditStatus.Cancelled)]
    public async Task Provider_failure_statuses_never_publish(LocalEditStatus status)
    {
        var provider = new FakeProvider((request, _) =>
            Task.FromResult(LocalEditResult.Failure(request.SessionId, request.AttemptId, status)));
        var session = CreateSession(provider);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed,
            await session.GenerateAsync("source", "instruction"));
        AssertFailedWithoutText(session.Snapshot, VoiceEditPreviewFailureReason.ProviderFailure);
    }

    [Theory]
    [InlineData(ProviderFailureKind.SynchronousThrow)]
    [InlineData(ProviderFailureKind.FaultedTask)]
    [InlineData(ProviderFailureKind.NullTask)]
    [InlineData(ProviderFailureKind.NullResult)]
    [InlineData(ProviderFailureKind.MalformedResult)]
    public async Task Provider_failures_are_coarse_and_observed(ProviderFailureKind kind)
    {
        var provider = new FakeProvider((request, _) => kind switch
        {
            ProviderFailureKind.SynchronousThrow => throw new SensitiveFailure("source secret"),
            ProviderFailureKind.FaultedTask => Task.FromException<LocalEditResult>(new SensitiveFailure("candidate secret")),
            ProviderFailureKind.NullTask => null!,
            ProviderFailureKind.NullResult => Task.FromResult<LocalEditResult>(null!),
            ProviderFailureKind.MalformedResult => Task.FromResult(MalformedSuccess(request.SessionId, request.AttemptId)),
            _ => throw new InvalidOperationException()
        });
        var session = CreateSession(provider);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed,
            await session.GenerateAsync("source secret", "instruction secret"));
        var snapshot = session.Snapshot;
        AssertFailedWithoutText(snapshot, VoiceEditPreviewFailureReason.ProviderFailure);
        Assert.DoesNotContain("secret", snapshot.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Already_cancelled_caller_token_prevents_provider_admission()
    {
        var provider = new FakeProvider((request, _) => Task.FromResult(Success(request.SessionId, request.AttemptId, "candidate")));
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var session = CreateSession(provider);

        var outcome = await session.GenerateAsync("source", "instruction", caller.Token);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Cancelled, outcome);
        Assert.Equal(0, provider.CallCount);
        Assert.Equal(VoiceEditPreviewState.Cancelled, session.Snapshot.State);
        AssertNoText(session.Snapshot);
    }

    [Fact]
    public async Task Cancellation_during_blocked_invocation_revokes_and_late_success_never_publishes()
    {
        var providerResult = NewSource<LocalEditResult>();
        var cancellationObserved = NewSource();
        LocalEditRequest? captured = null;
        var provider = new FakeProvider(async (request, token) =>
        {
            captured = request;
            using var registration = token.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(), cancellationObserved);
            return await providerResult.Task.ConfigureAwait(false);
        });
        var session = CreateSession(provider);
        var generating = session.GenerateAsync("source", "instruction");
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Cancel();
            Assert.Equal(VoiceEditPreviewState.Cancelled, session.Snapshot.State);
            AssertNoText(session.Snapshot);
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            providerResult.SetResult(Success(captured!.SessionId, captured.AttemptId, "stale candidate"));

            Assert.Equal(VoiceEditPreviewGenerateOutcome.Cancelled,
                await generating.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(VoiceEditPreviewState.Cancelled, session.Snapshot.State);
            AssertNoText(session.Snapshot);
        }
        finally
        {
            if (captured is not null)
                providerResult.TrySetResult(LocalEditResult.Failure(captured.SessionId, captured.AttemptId,
                    LocalEditStatus.GenerationFailed));
            session.Cancel();
            await ObserveAsync(generating);
        }
    }

    [Fact]
    public async Task Completed_old_caller_token_cannot_cancel_next_attempt()
    {
        var secondResult = NewSource<LocalEditResult>();
        LocalEditRequest? secondRequest = null;
        var call = 0;
        var provider = new FakeProvider((request, _) =>
        {
            if (Interlocked.Increment(ref call) == 1)
                return Task.FromResult(Success(request.SessionId, request.AttemptId, "first"));
            secondRequest = request;
            return secondResult.Task;
        });
        var session = CreateSession(provider);
        using var oldCaller = new CancellationTokenSource();
        Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
            await session.GenerateAsync("one", "edit one", oldCaller.Token));
        var second = session.GenerateAsync("two", "edit two");
        try
        {
            await provider.SecondCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            oldCaller.Cancel();
            Assert.Equal(VoiceEditPreviewState.Generating, session.Snapshot.State);
            secondResult.SetResult(Success(secondRequest!.SessionId, secondRequest.AttemptId, "second"));

            Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
                await second.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("second", session.Snapshot.Candidate);
        }
        finally
        {
            if (secondRequest is not null)
                secondResult.TrySetResult(LocalEditResult.Failure(secondRequest.SessionId, secondRequest.AttemptId,
                    LocalEditStatus.GenerationFailed));
            session.Cancel();
            await ObserveAsync(second);
        }
    }

    [Fact]
    public async Task Duplicate_generate_is_rejected_without_replacing_unsettled_attempt()
    {
        var providerResult = NewSource<LocalEditResult>();
        LocalEditRequest? firstRequest = null;
        var provider = new FakeProvider((request, _) => { firstRequest = request; return providerResult.Task; });
        var session = CreateSession(provider);
        var first = session.GenerateAsync("first", "instruction");
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var before = session.Snapshot;

            var duplicate = await session.GenerateAsync("second", "other");

            Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedBusy, duplicate);
            Assert.Equal(before.Revision, session.Snapshot.Revision);
            Assert.Equal(before.AttemptId, session.Snapshot.AttemptId);
            providerResult.SetResult(Success(firstRequest!.SessionId, firstRequest.AttemptId, "candidate"));
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (firstRequest is not null)
                providerResult.TrySetResult(LocalEditResult.Failure(firstRequest.SessionId, firstRequest.AttemptId,
                    LocalEditStatus.GenerationFailed));
            session.Cancel();
            await ObserveAsync(first);
        }
    }

    [Fact]
    public async Task New_accepted_generation_immediately_clears_old_preview()
    {
        var secondResult = NewSource<LocalEditResult>();
        LocalEditRequest? secondRequest = null;
        var call = 0;
        var provider = new FakeProvider((request, _) => Interlocked.Increment(ref call) == 1
            ? Task.FromResult(Success(request.SessionId, request.AttemptId, "old preview"))
            : CaptureSecond(request, secondResult, value => secondRequest = value));
        var session = CreateSession(provider);
        await session.GenerateAsync("old source", "old instruction");

        var second = session.GenerateAsync("new source", "new instruction");
        try
        {
            await provider.SecondCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(VoiceEditPreviewState.Generating, session.Snapshot.State);
            AssertNoText(session.Snapshot);
            secondResult.SetResult(Success(secondRequest!.SessionId, secondRequest.AttemptId, "new preview"));
            await second.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (secondRequest is not null)
                secondResult.TrySetResult(LocalEditResult.Failure(secondRequest.SessionId, secondRequest.AttemptId,
                    LocalEditStatus.GenerationFailed));
            session.Cancel();
            await ObserveAsync(second);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_and_invalidate_clear_ready_text_synchronously(bool invalidate)
    {
        var provider = new FakeProvider((request, _) => Task.FromResult(Success(request.SessionId, request.AttemptId, "candidate")));
        var session = CreateSession(provider);
        await session.GenerateAsync("source", "instruction");

        if (invalidate) session.Invalidate(); else session.Cancel();

        Assert.Equal(VoiceEditPreviewState.Cancelled, session.Snapshot.State);
        AssertNoText(session.Snapshot);
    }

    [Theory]
    [InlineData(OwnedReferenceRevocation.Cancel)]
    [InlineData(OwnedReferenceRevocation.Invalidate)]
    [InlineData(OwnedReferenceRevocation.CallerToken)]
    [InlineData(OwnedReferenceRevocation.Close)]
    public async Task Revocation_immediately_clears_owned_attempt_input_references(
        OwnedReferenceRevocation revocation)
    {
        const string source = "owned source reference";
        const string instruction = "owned instruction reference";
        var providerResult = NewSource<LocalEditResult>();
        LocalEditRequest? captured = null;
        var provider = new FakeProvider((request, _) =>
        {
            captured = request;
            return providerResult.Task;
        });
        using var caller = new CancellationTokenSource();
        var session = CreateSession(provider);
        var generating = session.GenerateAsync(source, instruction, caller.Token);
        Task? close = null;
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (revocation)
            {
                case OwnedReferenceRevocation.Cancel: session.Cancel(); break;
                case OwnedReferenceRevocation.Invalidate: session.Invalidate(); break;
                case OwnedReferenceRevocation.CallerToken: caller.Cancel(); break;
                case OwnedReferenceRevocation.Close: close = session.CloseAsync(); break;
                default: throw new InvalidOperationException();
            }

            AssertOwnedAttemptInputReferencesCleared(session);
            Assert.Equal(source, captured!.Source);
            Assert.Equal(instruction, captured.Instruction);
        }
        finally
        {
            if (captured is not null)
                providerResult.TrySetResult(LocalEditResult.Failure(captured.SessionId, captured.AttemptId,
                    LocalEditStatus.GenerationFailed));
            session.Cancel();
            await ObserveAsync(generating);
            if (close is not null) await ObserveAsync(close);
        }
    }

    [Fact]
    public async Task Close_is_stable_clears_text_and_does_not_dispose_borrowed_provider()
    {
        var provider = new FakeProvider((request, _) => Task.FromResult(Success(request.SessionId, request.AttemptId, "candidate")));
        var session = CreateSession(provider);
        await session.GenerateAsync("source", "instruction");

        var first = session.CloseAsync();
        var second = session.CloseAsync();

        Assert.Same(first, second);
        Assert.Equal(VoiceEditPreviewState.Closed, session.Snapshot.State);
        AssertNoText(session.Snapshot);
        Assert.Equal(0, provider.DisposeCount);
        Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedClosed,
            await session.GenerateAsync("other", "instruction"));
        session.Cancel();
        await first;
        Assert.Equal(0, provider.DisposeCount);
    }

    [Fact]
    public async Task Close_waits_for_actual_provider_and_cancellation_callback_completion()
    {
        var providerResult = NewSource<LocalEditResult>();
        var callbackEntered = NewSource();
        var callbackRelease = NewSource();
        LocalEditRequest? captured = null;
        var provider = new FakeProvider(async (request, token) =>
        {
            captured = request;
            using var registration = token.Register(() =>
            {
                callbackEntered.TrySetResult();
                callbackRelease.Task.GetAwaiter().GetResult();
            });
            return await providerResult.Task.ConfigureAwait(false);
        });
        var session = CreateSession(provider);
        var generating = session.GenerateAsync("source", "instruction");
        Task? close = null;
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            close = session.CloseAsync();
            Assert.Same(close, session.CloseAsync());
            Assert.Equal(VoiceEditPreviewState.Closing, session.Snapshot.State);
            AssertNoText(session.Snapshot);
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(close.IsCompleted);

            callbackRelease.SetResult();
            Assert.False(close.IsCompleted);
            providerResult.SetResult(Success(captured!.SessionId, captured.AttemptId, "stale"));
            await generating.WaitAsync(TimeSpan.FromSeconds(5));
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(VoiceEditPreviewState.Closed, session.Snapshot.State);
            Assert.Equal(0, provider.DisposeCount);
        }
        finally
        {
            callbackRelease.TrySetResult();
            if (captured is not null)
                providerResult.TrySetResult(LocalEditResult.Failure(captured.SessionId, captured.AttemptId,
                    LocalEditStatus.GenerationFailed));
            close ??= session.CloseAsync();
            await ObserveAsync(generating);
            await ObserveAsync(close);
        }
    }

    [Fact]
    public async Task Cancellation_callback_fault_is_observed_and_fails_closed()
    {
        var releaseProvider = NewSource();
        var callbackEntered = NewSource();
        var provider = new FakeProvider(async (request, token) =>
        {
            using var registration = token.Register(() =>
            {
                callbackEntered.TrySetResult();
                throw new SensitiveFailure("callback secret");
            });
            await releaseProvider.Task.ConfigureAwait(false);
            return Success(request.SessionId, request.AttemptId, "stale");
        });
        var session = CreateSession(provider);
        var generating = session.GenerateAsync("source", "instruction");
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Cancel();
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseProvider.SetResult();

            Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed,
                await generating.WaitAsync(TimeSpan.FromSeconds(5)));
            AssertFailedWithoutText(session.Snapshot, VoiceEditPreviewFailureReason.ProviderFailure);
        }
        finally
        {
            releaseProvider.TrySetResult();
            session.Cancel();
            await ObserveAsync(generating);
        }
    }

    [Fact]
    public async Task Cancellation_callback_can_reenter_close_without_deadlock()
    {
        var releaseProvider = NewSource();
        var callbackEntered = NewSource();
        VoiceEditPreviewSession? session = null;
        var provider = new FakeProvider(async (request, token) =>
        {
            using var registration = token.Register(() =>
            {
                _ = session!.CloseAsync();
                callbackEntered.TrySetResult();
            });
            await releaseProvider.Task.ConfigureAwait(false);
            return Success(request.SessionId, request.AttemptId, "stale");
        });
        session = CreateSession(provider);
        var generating = session.GenerateAsync("source", "instruction");
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Cancel();
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseProvider.SetResult();

            await generating.WaitAsync(TimeSpan.FromSeconds(5));
            await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(VoiceEditPreviewState.Closed, session.Snapshot.State);
        }
        finally
        {
            releaseProvider.TrySetResult();
            session.Cancel();
            await ObserveAsync(generating);
            await ObserveAsync(session.CloseAsync());
        }
    }

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public async Task Invalid_idle_input_clears_preview_and_does_not_call_provider(string? source, string? instruction)
    {
        var provider = new FakeProvider((request, _) => Task.FromResult(Success(request.SessionId, request.AttemptId, "candidate")));
        var session = CreateSession(provider);
        await session.GenerateAsync("valid", "valid instruction");
        var calls = provider.CallCount;

        var outcome = await session.GenerateAsync(source, instruction);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed, outcome);
        Assert.Equal(calls, provider.CallCount);
        AssertFailedWithoutText(session.Snapshot, VoiceEditPreviewFailureReason.InvalidInput);
    }

    [Theory]
    [MemberData(nameof(ValidBoundaryInputs))]
    public async Task Valid_utf8_boundaries_are_admitted_without_normalization(string source, string instruction)
    {
        LocalEditRequest? captured = null;
        var provider = new FakeProvider((request, _) =>
        {
            captured = request;
            return Task.FromResult(Success(request.SessionId, request.AttemptId, "candidate"));
        });
        var session = CreateSession(provider);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.PreviewReady,
            await session.GenerateAsync(source, instruction));
        Assert.Equal(source, captured!.Source);
        Assert.Equal(instruction, captured.Instruction);
    }

    [Fact]
    public async Task Invalid_utf16_is_rejected_before_retention_or_provider_call()
    {
        var provider = new FakeProvider((request, _) =>
            Task.FromResult(Success(request.SessionId, request.AttemptId, "candidate")));
        var session = CreateSession(provider);

        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed,
            await session.GenerateAsync(new string((char)0xd800, 1), "instruction"));
        Assert.Equal(VoiceEditPreviewGenerateOutcome.Failed,
            await session.GenerateAsync("source", new string((char)0xdfff, 1)));

        Assert.Equal(0, provider.CallCount);
        AssertFailedWithoutText(session.Snapshot, VoiceEditPreviewFailureReason.InvalidInput);
    }

    [Fact]
    public async Task Busy_and_closed_precedence_do_not_replace_current_work()
    {
        var pending = NewSource<LocalEditResult>();
        LocalEditRequest? request = null;
        var provider = new FakeProvider((value, _) => { request = value; return pending.Task; });
        var session = CreateSession(provider);
        var generating = session.GenerateAsync("source", "instruction");
        Task? close = null;
        try
        {
            await provider.Called.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var current = session.Snapshot;

            Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedBusy,
                await session.GenerateAsync(null, null));
            Assert.Equal(current.Revision, session.Snapshot.Revision);
            close = session.CloseAsync();
            var closing = session.Snapshot;
            Assert.Equal(VoiceEditPreviewGenerateOutcome.RejectedClosed,
                await session.GenerateAsync(null, null));
            Assert.Equal(closing.Revision, session.Snapshot.Revision);

            pending.SetResult(Success(request!.SessionId, request.AttemptId, "stale"));
            await generating.WaitAsync(TimeSpan.FromSeconds(5));
            await close.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (request is not null)
                pending.TrySetResult(LocalEditResult.Failure(request.SessionId, request.AttemptId,
                    LocalEditStatus.GenerationFailed));
            close ??= session.CloseAsync();
            await ObserveAsync(generating);
            await ObserveAsync(close);
        }
    }

    [Fact]
    public void Constructor_rejects_null_borrowed_dependencies_without_disposing()
    {
        var provider = new FakeProvider((_, _) => throw new InvalidOperationException());

        Assert.Throws<ArgumentNullException>(() => new VoiceEditPreviewSession(null!, Model()));
        Assert.Throws<ArgumentNullException>(() => new VoiceEditPreviewSession(provider, null!));
        Assert.Equal(0, provider.DisposeCount);
    }

    [Fact]
    public async Task Snapshot_ToString_is_explicitly_redacted()
    {
        const string secret = "sensitive source candidate";
        var provider = new FakeProvider((request, _) => Task.FromResult(Success(request.SessionId, request.AttemptId, secret)));
        var session = CreateSession(provider);
        await session.GenerateAsync(secret, "sensitive instruction");

        var rendered = session.Snapshot.ToString();

        Assert.Equal("VoiceEditPreviewSnapshot([redacted])", rendered);
        Assert.DoesNotContain("sensitive", rendered, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string?, string?> InvalidInputs => new()
    {
        { null, "instruction" },
        { "", "instruction" },
        { "source", null },
        { "source", "" },
        { "source", " \t\r\n" },
        { "source\0", "instruction" },
        { "source", "instruction\0" },
        { new string('s', LocalEditLimits.SourceBytes + 1), "instruction" },
        { "source", new string('i', LocalEditLimits.InstructionBytes + 1) }
    };

    public static TheoryData<string, string> ValidBoundaryInputs => new()
    {
        { new string('s', LocalEditLimits.SourceBytes), new string('i', LocalEditLimits.InstructionBytes) },
        { new string('é', LocalEditLimits.SourceBytes / 2), " instruction " },
        { "   ", "\tedit\t" }
    };

    private static VoiceEditPreviewSession CreateSession(FakeProvider provider) => new(provider, Model());

    private static LocalEditModelSpec Model() => new(@"C:\models\fixture.gguf", 7, ModelHex,
        LocalEditTemplateProfileId.SyntheticFixture);

    private static LocalEditResult Success(Guid sessionId, Guid attemptId, string text)
    {
        var profile = new LocalEditProfile(Engine, Build, 7, ModelHash, TemplateHash,
            LocalEditTemplateProfileId.SyntheticFixture, ["<fixture-control>"], syntheticFixture: true);
        var candidate = LocalEditCandidate.Create(text);
        var evidence = LocalEditEvidence.Create(7, ModelHash, TemplateHash,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        return LocalEditResult.Completed(sessionId, attemptId, candidate, evidence, profile);
    }

    private static LocalEditResult MalformedSuccess(Guid sessionId, Guid attemptId)
    {
        var constructor = typeof(LocalEditResult).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        return (LocalEditResult)constructor.Invoke([sessionId, attemptId, LocalEditStatus.Succeeded, null, null]);
    }

    private static Task<LocalEditResult> CaptureSecond(LocalEditRequest request,
        TaskCompletionSource<LocalEditResult> result, Action<LocalEditRequest> capture)
    {
        capture(request);
        return result.Task;
    }

    private static void AssertFailedWithoutText(VoiceEditPreviewSnapshot snapshot,
        VoiceEditPreviewFailureReason reason)
    {
        Assert.Equal(VoiceEditPreviewState.Failed, snapshot.State);
        Assert.Equal(reason, snapshot.FailureReason);
        AssertNoText(snapshot);
    }

    private static void AssertNoText(VoiceEditPreviewSnapshot snapshot)
    {
        Assert.Null(snapshot.Source);
        Assert.Null(snapshot.Instruction);
        Assert.Null(snapshot.Candidate);
    }

    private static void AssertOwnedAttemptInputReferencesCleared(VoiceEditPreviewSession session)
    {
        var attempt = typeof(VoiceEditPreviewSession).GetField("_active",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var attemptType = attempt.GetType();
        Assert.Null(attemptType.GetProperty("Source", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(attempt));
        Assert.Null(attemptType.GetProperty("Instruction", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(attempt));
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

    public enum ProviderFailureKind
    {
        SynchronousThrow,
        FaultedTask,
        NullTask,
        NullResult,
        MalformedResult
    }

    public enum OwnedReferenceRevocation
    {
        Cancel,
        Invalidate,
        CallerToken,
        Close
    }

    private sealed class SensitiveFailure(string message) : Exception(message);

    private sealed class FakeProvider(
        Func<LocalEditRequest, CancellationToken, Task<LocalEditResult>> generate) : ILocalEditProvider
    {
        private int _callCount;
        internal int CallCount => Volatile.Read(ref _callCount);
        internal int DisposeCount { get; private set; }
        internal TaskCompletionSource Called { get; } = NewSource();
        internal TaskCompletionSource SecondCalled { get; } = NewSource();

        public Task<LocalEditResult> GenerateAsync(LocalEditRequest request, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _callCount);
            Called.TrySetResult();
            if (count >= 2) SecondCalled.TrySetResult();
            return generate(request, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }

    }
}
