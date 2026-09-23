using System.Security.Cryptography;
using System.Buffers.Binary;

namespace WhisperDesk.Core.Tests;

public sealed class LocalEditProviderTests
{
    private static readonly byte[] Engine = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
    private static readonly byte[] Build = Enumerable.Range(21, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Model = Enumerable.Range(53, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Template = Enumerable.Range(85, 32).Select(i => (byte)i).ToArray();
    private static readonly string ModelHex = Convert.ToHexString(Model).ToLowerInvariant();

    [Fact]
    public void ExpandedControlInventoryAndEntryCountBoundaryAreAccepted()
    {
        var reviewed = ReviewedControls();
        Assert.Equal(276, reviewed.Length);
        var reviewedProfile = Profile(reviewed);
        Assert.Equal(LocalEditStatus.UnsupportedControlContent,
            LocalEditValidation.ValidateRequest(Request(reviewed[32], "rewrite"), reviewedProfile));
        Assert.Equal(LocalEditStatus.UnsupportedControlContent,
            LocalEditValidation.ValidateRequest(Request("source", reviewed[33]), reviewedProfile));
        Assert.Equal(LocalEditStatus.UnsupportedControlContent,
            LocalEditValidation.ValidateRequest(Request(reviewed[^1], "rewrite"), reviewedProfile));

        var controls = Enumerable.Range(0, 320).Select(index => $"control-{index:D3}").ToArray();
        _ = Profile(controls);
        Assert.Throws<ArgumentException>(() => Profile(controls.Append("control-320")));
    }

    [Fact]
    public void EntryEnumerationStopsAfterTheThreeHundredTwentyFirstItem()
    {
        static IEnumerable<string> ThrowsIfAdvancedPastBoundary()
        {
            for (var index = 0; index < 321; index++) yield return $"control-{index:D3}";
            throw new InvalidOperationException("enumerated beyond bounded rejection");
        }

        var exception = Record.Exception(() => Profile(ThrowsIfAdvancedPastBoundary()));
        Assert.IsType<ArgumentException>(exception);
    }

    [Fact]
    public void AggregateAndIndividualUtf8SpellingBoundariesAreEnforced()
    {
        var prefix = Enumerable.Range(0, 64)
            .Select(index => $"{index:D2}" + new string('a', 125))
            .ToArray();
        _ = Profile(prefix.Append(new string('b', 64)));
        Assert.Throws<ArgumentException>(() => Profile(prefix.Append(new string('b', 65))));
        Assert.Throws<ArgumentException>(() => Profile([new string('é', 65)]));
    }

    [Fact]
    public void ProfileRejectsMalformedSpellingsAndDefensivelyCopiesAcceptedEntries()
    {
        Assert.Throws<ArgumentException>(() => Profile(["duplicate", "duplicate"]));
        Assert.Throws<ArgumentException>(() => Profile(["nul\0value"]));
        Assert.Throws<ArgumentException>(() => Profile(["\ud800"]));

        var controls = new[] { "original-control" };
        var profile = Profile(controls);
        controls[0] = "mutated-control";
        Assert.Equal(LocalEditStatus.UnsupportedControlContent,
            LocalEditValidation.ValidateRequest(Request("original-control", "rewrite"), profile));
        Assert.Null(LocalEditValidation.ValidateRequest(Request("mutated-control", "rewrite"), profile));
    }

    [Theory]
    [InlineData("<|audio_pad|>")]
    [InlineData("[PAD248077]")]
    [InlineData("[PAD248319]")]
    public void NewlyAdmittedControlsRemainRejectedInCompletedCandidates(string forbidden)
    {
        var profile = Profile(ReviewedControls());
        var candidate = LocalEditCandidate.Create($"candidate {forbidden}");
        var evidence = LocalEditEvidence.Create(7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);

        Assert.Throws<ArgumentException>(() => LocalEditResult.Completed(
            Guid.NewGuid(), Guid.NewGuid(), candidate, evidence, profile));
    }

    [Fact]
    public async Task UnicodeCandidateIsWithheldUntilEndEofExitAndRetirement()
    {
        var owner = new FakeLocalEditAttemptOwner(autoConfirmRetirement: false);
        var (provider, request, _) = Create(owner);
        var candidate = "  Héllo 🌍\r\n";
        var helloBytes = LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build);
        var candidateBytes = LocalEditWire.EncodeCandidate(request.SessionId, request.AttemptId, candidate, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var encodedCandidate = System.Text.Encoding.UTF8.GetBytes(candidate);
        var endBytes = LocalEditWire.EncodeEnd(request.SessionId, request.AttemptId, LocalEditEndOutcome.Candidate,
            checked((uint)encodedCandidate.Length), SHA256.HashData(encodedCandidate), 0);
        var peerBytes = helloBytes.Concat(candidateBytes).Concat(endBytes).ToArray();
        owner.Stream.Feed(peerBytes[..7], peerBytes[7..73], peerBytes[73..]);
        var generation = provider.GenerateAsync(request, CancellationToken.None);
        await owner.Stream.WriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var begin = owner.Stream.Written;
        Assert.Equal((ushort)LocalEditMessageKind.Begin, BinaryPrimitives.ReadUInt16LittleEndian(begin.AsSpan(6)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(begin.AsSpan(44)));
        var bodyOffset = LocalEditWire.HeaderBytes;
        Assert.Equal(request.Source, ReadWireText(begin, ref bodyOffset));
        Assert.Equal(request.Instruction, ReadWireText(begin, ref bodyOffset));
        Assert.Equal(request.Model.LocalAbsolutePath, ReadWireText(begin, ref bodyOffset));
        Assert.False(generation.IsCompleted);
        owner.Stream.CompleteReads();
        await Task.Yield();
        Assert.False(generation.IsCompleted);
        owner.CompleteExit();
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(generation.IsCompleted);
        owner.CompleteRetirement();

        var result = await generation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.IsSuccess);
        Assert.Equal(candidate, result.Candidate!.Text);
        Assert.Equal("LocalEditCandidate([redacted])", result.Candidate.ToString());
        Assert.Equal("LocalEditEvidence([redacted])", result.Evidence!.ToString());
        Assert.Equal(1, owner.RetirementRequestCount);
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData("", "rewrite", LocalEditStatus.InvalidRequest)]
    [InlineData("text", "   ", LocalEditStatus.InvalidRequest)]
    [InlineData("bad\0text", "rewrite", LocalEditStatus.InvalidRequest)]
    [InlineData("<fixture-control>", "rewrite", LocalEditStatus.UnsupportedControlContent)]
    public async Task RejectedTextNeverCreatesOwner(string source, string instruction, LocalEditStatus expected)
    {
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory, Profile(), new ManualTimeProvider());
        var request = Request(source, instruction);
        var result = await provider.GenerateAsync(request, CancellationToken.None);
        Assert.Equal(expected, result.Status);
        Assert.Equal(0, factory.CreateCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Utf8BoundariesAndInvalidSurrogateAreRejectedBeforeOwner()
    {
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory, Profile(), new ManualTimeProvider());
        Assert.Equal(LocalEditStatus.InputTooLarge, (await provider.GenerateAsync(Request(new string('é', 8193), "x"), default)).Status);
        Assert.Equal(LocalEditStatus.InvalidRequest, (await provider.GenerateAsync(Request("\ud800", "x"), default)).Status);
        Assert.Equal(0, factory.CreateCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public void ExactManagedUtf8BoundariesAreAcceptedWithoutNormalization()
    {
        var profile = Profile();
        Assert.Null(LocalEditValidation.ValidateRequest(Request(new string('é', 8192), new string('x', 4096)), profile));
        Assert.Equal(LocalEditStatus.InputTooLarge,
            LocalEditValidation.ValidateRequest(Request(new string('é', 8193), "x"), profile));
        Assert.Equal(LocalEditStatus.InputTooLarge,
            LocalEditValidation.ValidateRequest(Request("x", new string('x', 4097)), profile));
    }

    [Fact]
    public async Task AlreadyCancelledRequestAndRegistrationRaceCreateNoUntrackedOwner()
    {
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory, Profile(), new ManualTimeProvider());
        using var already = new CancellationTokenSource();
        already.Cancel();
        Assert.Equal(LocalEditStatus.Cancelled, (await provider.GenerateAsync(Request(), already.Token)).Status);
        Assert.Equal(0, factory.CreateCount);

        var owner = new FakeLocalEditAttemptOwner();
        factory.Enqueue(owner);
        using var raced = new CancellationTokenSource();
        factory.DuringCreate = raced.Cancel;
        var result = await provider.GenerateAsync(Request(), raced.Token);
        Assert.Equal(LocalEditStatus.Cancelled, result.Status);
        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(0, owner.OpenCount);
        Assert.Equal(1, owner.RetirementRequestCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DeadlineTimerUsesBudgetRemainingFromAdmission()
    {
        var clock = new ManualTimeProvider();
        var owner = new FakeLocalEditAttemptOwner(holdOpen: true);
        var factory = new FakeLocalEditPeerFactory { DuringCreate = () => clock.AdvanceMonotonic(TimeSpan.FromSeconds(119)) };
        factory.Enqueue(owner);
        var provider = new LocalEditProvider(factory, Profile(), clock);
        var generation = provider.GenerateAsync(Request(), default);
        await owner.OpenCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        clock.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        owner.CompleteOpen();
        Assert.Equal(LocalEditStatus.TimedOut,
            (await generation.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData(@"C:/models/x.gguf")]
    [InlineData(@"\\server\share\x.gguf")]
    [InlineData(@"C:\models\..\x.gguf")]
    [InlineData(@"C:\models\CON.gguf")]
    [InlineData(@"C:\models\CON .gguf")]
    [InlineData(@"C:\models\x.gguf:stream")]
    public async Task InvalidLocalPathIsRejectedWithoutTouchingDisk(string path)
    {
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory, Profile(), new ManualTimeProvider());
        var result = await provider.GenerateAsync(Request(modelPath: path), default);
        Assert.Equal(LocalEditStatus.InvalidRequest, result.Status);
        Assert.Equal(0, factory.CreateCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task ModelAndTemplateMismatchesHaveFiniteStatusesBeforeOwner()
    {
        var factory = new FakeLocalEditPeerFactory();
        var provider = new LocalEditProvider(factory, Profile(), new ManualTimeProvider());
        Assert.Equal(LocalEditStatus.UnsupportedModelOrTemplate,
            (await provider.GenerateAsync(Request(profile: LocalEditTemplateProfileId.Qwen35_2B_NoThinking), default)).Status);
        Assert.Equal(LocalEditStatus.InvalidRequest,
            (await provider.GenerateAsync(Request(profile: (LocalEditTemplateProfileId)2), default)).Status);
        Assert.Equal(LocalEditStatus.ModelIdentityMismatch,
            (await provider.GenerateAsync(Request(expectedBytes: 8), default)).Status);
        Assert.Equal(0, factory.CreateCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task FactoryAndOpenFailuresAreFiniteAndRedacted()
    {
        var factory = new FakeLocalEditPeerFactory { FailCreate = true };
        var provider = new LocalEditProvider(factory, Profile(), new ManualTimeProvider());
        var createFailure = await provider.GenerateAsync(Request("secret-source"), default);
        Assert.Equal(LocalEditStatus.RuntimeUnavailable, createFailure.Status);
        Assert.DoesNotContain("secret", createFailure.ToString(), StringComparison.OrdinalIgnoreCase);

        factory.FailCreate = false;
        var owner = new FakeLocalEditAttemptOwner(holdOpen: true);
        factory.Enqueue(owner);
        var generation = provider.GenerateAsync(Request(), default);
        await owner.OpenCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        owner.FailOpen();
        var openFailure = await generation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.RuntimeUnavailable, openFailure.Status);
        Assert.DoesNotContain("secret-open-diagnostic", openFailure.ToString(), StringComparison.Ordinal);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task OwnerIsStoredBeforeOpenAndCancellationReachesSameOwner()
    {
        var owner = new FakeLocalEditAttemptOwner(holdOpen: true, autoConfirmRetirement: false);
        var (provider, request, clock) = Create(owner);
        using var cancellation = new CancellationTokenSource();
        var generation = provider.GenerateAsync(request, cancellation.Token);
        await owner.OpenCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.Busy, (await provider.GenerateAsync(Request(), default)).Status);
        cancellation.Cancel();
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, owner.OpenCount);
        Assert.Equal(1, owner.RetirementRequestCount);
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.CleanupUnconfirmed, (await generation.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.Equal(LocalEditStatus.CleanupUnconfirmed, (await provider.GenerateAsync(Request(), default)).Status);

        var cleanupJoined = GetCleanupJoined(provider);
        owner.CompleteOpen();
        owner.CompleteRetirement();
        Assert.Empty(owner.Stream.Written);
        await cleanupJoined.WaitAsync(TimeSpan.FromSeconds(2));
        var replacement = new FakeLocalEditAttemptOwner();
        replacement.CompleteExit();
        ((FakeLocalEditPeerFactory)GetFactory(provider)).Enqueue(replacement);
        var freshRequest = Request();
        replacement.Stream.Feed(
            LocalEditWire.EncodeHello(freshRequest.SessionId, freshRequest.AttemptId, Engine, Build),
            LocalEditWire.EncodeFailure(freshRequest.SessionId, freshRequest.AttemptId, LocalEditWireFailure.OutputLimit),
            LocalEditWire.EncodeEnd(freshRequest.SessionId, freshRequest.AttemptId, LocalEditEndOutcome.Failure,
                0, new byte[32], (ushort)LocalEditWireFailure.OutputLimit));
        replacement.Stream.CompleteReads();
        Assert.Equal(LocalEditStatus.OutputLimit,
            (await provider.GenerateAsync(freshRequest, default).WaitAsync(TimeSpan.FromSeconds(2))).Status);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task OwnerConfirmationCannotReleaseSlotWhileProviderReadIsHeld()
    {
        var owner = new FakeLocalEditAttemptOwner(autoConfirmRetirement: true);
        owner.Stream.IgnoreReadCancellation = true;
        var (provider, request, clock) = Create(owner);
        owner.Stream.Feed(LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build));
        using var cancellation = new CancellationTokenSource();
        var generation = provider.GenerateAsync(request, cancellation.Token);
        await owner.Stream.WriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await owner.Stream.ReadWaiting.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cancellation.Cancel();
        await owner.RetirementConfirmationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.CleanupUnconfirmed,
            (await generation.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.Equal(LocalEditStatus.CleanupUnconfirmed,
            (await provider.GenerateAsync(Request(), default)).Status);

        var cleanupJoined = GetCleanupJoined(provider);
        owner.Stream.CompleteReads();
        await owner.Stream.EofReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cleanupJoined.WaitAsync(TimeSpan.FromSeconds(2));
        var replacement = new FakeLocalEditAttemptOwner();
        replacement.CompleteExit();
        ((FakeLocalEditPeerFactory)GetFactory(provider)).Enqueue(replacement);
        var freshRequest = Request();
        replacement.Stream.Feed(
            LocalEditWire.EncodeHello(freshRequest.SessionId, freshRequest.AttemptId, Engine, Build),
            LocalEditWire.EncodeFailure(freshRequest.SessionId, freshRequest.AttemptId, LocalEditWireFailure.OutputLimit),
            LocalEditWire.EncodeEnd(freshRequest.SessionId, freshRequest.AttemptId, LocalEditEndOutcome.Failure,
                0, new byte[32], (ushort)LocalEditWireFailure.OutputLimit));
        replacement.Stream.CompleteReads();
        Assert.Equal(LocalEditStatus.OutputLimit,
            (await provider.GenerateAsync(freshRequest, default).WaitAsync(TimeSpan.FromSeconds(2))).Status);
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TimeoutAtOpeningReadCandidateAndEndBarriersIsTerminal(int barrier)
    {
        var owner = new FakeLocalEditAttemptOwner(holdOpen: barrier == 0);
        var (provider, request, clock) = Create(owner);
        var hello = LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build);
        var text = "candidate";
        var candidate = LocalEditWire.EncodeCandidate(request.SessionId, request.AttemptId, text, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var textBytes = System.Text.Encoding.UTF8.GetBytes(text);
        var end = LocalEditWire.EncodeEnd(request.SessionId, request.AttemptId, LocalEditEndOutcome.Candidate,
            checked((uint)textBytes.Length), SHA256.HashData(textBytes), 0);
        if (barrier > 0) owner.Stream.Feed(hello);
        var generation = provider.GenerateAsync(request, default);
        if (barrier == 0) await owner.OpenCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        else
        {
            await owner.Stream.WriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (barrier >= 2)
            {
                owner.Stream.Feed(candidate);
                await owner.Stream.WaitForBytesReadAsync(hello.Length + candidate.Length).WaitAsync(TimeSpan.FromSeconds(2));
            }
            if (barrier == 3)
            {
                owner.Stream.Feed(end);
                await owner.Stream.WaitForBytesReadAsync(hello.Length + candidate.Length + end.Length).WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        clock.AdvanceMonotonic(TimeSpan.FromSeconds(120));
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (barrier == 0) owner.CompleteOpen();
        Assert.Equal(LocalEditStatus.TimedOut,
            (await generation.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task CleanupJustBeforeObservationBoundaryPublishesWithoutQuarantine()
    {
        var owner = new FakeLocalEditAttemptOwner(autoConfirmRetirement: false);
        var (provider, request, clock) = Create(owner);
        FeedSuccess(owner, request, "candidate");
        owner.CompleteExit();
        var generation = provider.GenerateAsync(request, default);
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(1999));
        owner.CompleteRetirement();
        Assert.True((await generation.WaitAsync(TimeSpan.FromSeconds(2))).IsSuccess);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task CleanupDoesNotDisposeRegistrationUnderLifecycleGate()
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        var lifecycleGate = typeof(LocalEditProvider).GetField("_gate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;
        var cleanupEnteredOutsideGate = false;
        var cleanupProbeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.OnRetirementConfirmationGet = () =>
        {
            cleanupEnteredOutsideGate = !Monitor.IsEntered(lifecycleGate);
            cleanupProbeCompleted.TrySetResult();
        };
        using var cancellation = new CancellationTokenSource();
        FeedSuccess(owner, request, "candidate");
        Task<LocalEditResult>? generation = null;
        Task? cancellationTask = null;
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocker = cancellation.Token.Register(() =>
        {
            callbackEntered.TrySetResult();
            releaseCallback.Task.GetAwaiter().GetResult();
        });
        try
        {
            generation = provider.GenerateAsync(request, cancellation.Token);
            await owner.Stream.WriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellationTask = Task.Run(cancellation.Cancel);
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            owner.CompleteExit();
            await cleanupProbeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            releaseCallback.TrySetResult();

            Assert.Equal(LocalEditStatus.Cancelled,
                (await generation.WaitAsync(TimeSpan.FromSeconds(2))).Status);
            Assert.True(cleanupEnteredOutsideGate);
            await cancellationTask.WaitAsync(TimeSpan.FromSeconds(2));
            await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseCallback.TrySetResult();
            owner.Stream.CompleteReads();
            owner.CompleteExit();
            owner.CompleteRetirement();
            await DrainAsync(cancellationTask);
            await DrainAsync(generation);
            await DrainAsync(provider.DisposeAsync().AsTask());
        }

        static async Task DrainAsync(Task? operation)
        {
            if (operation is null) return;
            try { await operation.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task CancellationAtCandidateEndAndEofBarriersNeverPublishes(int barrier)
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        using var cancellation = new CancellationTokenSource();
        var hello = LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build);
        var text = "late candidate";
        var candidate = LocalEditWire.EncodeCandidate(request.SessionId, request.AttemptId, text, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var textBytes = System.Text.Encoding.UTF8.GetBytes(text);
        var end = LocalEditWire.EncodeEnd(request.SessionId, request.AttemptId, LocalEditEndOutcome.Candidate,
            checked((uint)textBytes.Length), SHA256.HashData(textBytes), 0);
        owner.Stream.Feed(hello);
        var generation = provider.GenerateAsync(request, cancellation.Token);
        await owner.Stream.WriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        owner.Stream.Feed(candidate);
        await owner.Stream.WaitForBytesReadAsync(hello.Length + candidate.Length).WaitAsync(TimeSpan.FromSeconds(2));
        if (barrier >= 2)
        {
            owner.Stream.Feed(end);
            await owner.Stream.WaitForBytesReadAsync(hello.Length + candidate.Length + end.Length).WaitAsync(TimeSpan.FromSeconds(2));
        }
        if (barrier == 3) owner.Stream.CompleteReads();
        cancellation.Cancel();
        if (barrier == 3) owner.CompleteExit();
        var result = await generation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.Cancelled, result.Status);
        Assert.Null(result.Candidate);
        Assert.Equal(1, owner.RetirementRequestCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task ForbiddenCandidateSplitAcrossReadsIsProtocolViolation()
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        var hello = LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build);
        var candidate = LocalEditWire.EncodeCandidate(request.SessionId, request.AttemptId,
            "prefix <fixture-control> suffix", 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var split = Array.IndexOf(candidate, (byte)'c', 52);
        owner.Stream.Feed(hello[..17], hello[17..], candidate[..split], candidate[split..]);
        owner.Stream.CompleteReads();
        var result = await provider.GenerateAsync(request, default);
        Assert.Equal(LocalEditStatus.ProtocolViolation, result.Status);
        Assert.Null(result.Candidate);
        Assert.Equal(1, owner.RetirementRequestCount);
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task IdentityOrderDigestAndTrailingViolationsRetireWithoutText(int variant)
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        var hello = LocalEditWire.EncodeHello(
            variant == 1 ? Guid.NewGuid() : request.SessionId, request.AttemptId, Engine, Build);
        var text = "candidate";
        var candidate = LocalEditWire.EncodeCandidate(request.SessionId, request.AttemptId, text, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        if (variant == 3) digest[0] ^= 0xff;
        var end = LocalEditWire.EncodeEnd(request.SessionId, request.AttemptId, LocalEditEndOutcome.Candidate,
            checked((uint)System.Text.Encoding.UTF8.GetByteCount(text)), digest, 0);
        owner.Stream.Feed(hello);
        if (variant == 2) owner.Stream.Feed(end);
        else if (variant != 1) owner.Stream.Feed(candidate, end);
        if (variant == 4) owner.Stream.Feed([0x7f]);
        owner.Stream.CompleteReads();
        owner.CompleteExit();

        var result = await provider.GenerateAsync(request, default);
        Assert.Equal(LocalEditStatus.ProtocolViolation, result.Status);
        Assert.Null(result.Candidate);
        Assert.Equal(1, owner.RetirementRequestCount);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DisposalAfterBeginNeverPublishesLateText()
    {
        var owner = new FakeLocalEditAttemptOwner(autoConfirmRetirement: false);
        var (provider, request, _) = Create(owner);
        owner.Stream.Feed(LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build));
        var generation = provider.GenerateAsync(request, default);
        await owner.Stream.WriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.Busy, (await provider.GenerateAsync(Request(), default)).Status);
        var disposal = provider.DisposeAsync().AsTask();
        owner.CompleteExit();
        owner.CompleteRetirement();
        owner.Stream.CompleteReads();
        var result = await generation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.IsSuccess);
        Assert.Null(result.Candidate);
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ValidFailureNeedsEndEofExitAndCleanupAndCarriesNoCandidate()
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        owner.Stream.Feed(
            LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build),
            LocalEditWire.EncodeFailure(request.SessionId, request.AttemptId, LocalEditWireFailure.OutputLimit),
            LocalEditWire.EncodeEnd(request.SessionId, request.AttemptId, LocalEditEndOutcome.Failure, 0, new byte[32], (ushort)LocalEditWireFailure.OutputLimit));
        owner.Stream.CompleteReads();
        owner.CompleteExit();
        var result = await provider.GenerateAsync(request, default);
        Assert.Equal(LocalEditStatus.OutputLimit, result.Status);
        Assert.Null(result.Candidate);
        Assert.Null(result.Evidence);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task NonzeroExitAfterValidCandidateIsChildFailed()
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        FeedSuccess(owner, request, "candidate");
        owner.CompleteExit(9);
        var result = await provider.GenerateAsync(request, default);
        Assert.Equal(LocalEditStatus.ChildFailed, result.Status);
        Assert.Null(result.Candidate);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DelayedTimerCannotPublishAfterMonotonicDeadlineAndUtcJumpDoesNotExpire()
    {
        var owner = new FakeLocalEditAttemptOwner(autoConfirmRetirement: false);
        var (provider, request, clock) = Create(owner);
        FeedSuccess(owner, request, "candidate");
        owner.CompleteExit();
        var generation = provider.GenerateAsync(request, default);
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.AdjustUtc(TimeSpan.FromDays(500));
        Assert.False(generation.IsCompleted);
        clock.AdvanceMonotonicWithoutFiring(TimeSpan.FromSeconds(121));
        owner.CompleteRetirement();
        var result = await generation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.TimedOut, result.Status);
        Assert.Null(result.Candidate);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task UtcJumpDoesNotExpireOtherwiseValidPublication()
    {
        var owner = new FakeLocalEditAttemptOwner(autoConfirmRetirement: false);
        var (provider, request, clock) = Create(owner);
        FeedSuccess(owner, request, "candidate");
        owner.CompleteExit();
        var generation = provider.GenerateAsync(request, default);
        await owner.RetirementRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.AdjustUtc(TimeSpan.FromDays(500));
        owner.CompleteRetirement();
        Assert.True((await generation.WaitAsync(TimeSpan.FromSeconds(2))).IsSuccess);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task CancellationAfterCommittedSuccessDoesNotRetroactivelyAlterResult()
    {
        var owner = new FakeLocalEditAttemptOwner();
        var (provider, request, _) = Create(owner);
        using var cancellation = new CancellationTokenSource();
        FeedSuccess(owner, request, "candidate");
        owner.CompleteExit();
        var result = await provider.GenerateAsync(request, cancellation.Token);
        cancellation.Cancel();
        Assert.True(result.IsSuccess);
        Assert.Equal("candidate", result.Candidate!.Text);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DisposeIsLatchedAndJoinsUnconfirmedCleanup()
    {
        var owner = new FakeLocalEditAttemptOwner(holdOpen: true, autoConfirmRetirement: false);
        var (provider, request, clock) = Create(owner);
        var generation = provider.GenerateAsync(request, default);
        await owner.OpenCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var firstDispose = provider.DisposeAsync().AsTask();
        var secondDispose = provider.DisposeAsync().AsTask();
        Assert.Equal(LocalEditStatus.Disposed, (await provider.GenerateAsync(Request(), default)).Status);
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(2));
        Assert.Equal(LocalEditStatus.CleanupUnconfirmed, (await generation.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.False(firstDispose.IsCompleted);
        Assert.Same(firstDispose, secondDispose);
        owner.CompleteOpen();
        owner.CompleteRetirement();
        await firstDispose.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static (LocalEditProvider Provider, LocalEditRequest Request, ManualTimeProvider Clock) Create(FakeLocalEditAttemptOwner owner)
    {
        var factory = new FakeLocalEditPeerFactory();
        factory.Enqueue(owner);
        var clock = new ManualTimeProvider();
        return (new LocalEditProvider(factory, Profile(), clock), Request(), clock);
    }

    private static LocalEditProfile Profile() => Profile(["<fixture-control>"]);

    private static LocalEditProfile Profile(IEnumerable<string> forbiddenControls) =>
        new(Engine, Build, 7, Model, Template, LocalEditTemplateProfileId.SyntheticFixture,
            forbiddenControls, syntheticFixture: true);

    private static string[] ReviewedControls()
    {
        string[] active =
        [
            "<|endoftext|>", "<|im_start|>", "<|im_end|>",
            "<|object_ref_start|>", "<|object_ref_end|>", "<|box_start|>", "<|box_end|>",
            "<|quad_start|>", "<|quad_end|>", "<|vision_start|>", "<|vision_end|>",
            "<|vision_pad|>", "<|image_pad|>", "<|video_pad|>", "<tool_call>", "</tool_call>",
            "<|fim_prefix|>", "<|fim_middle|>", "<|fim_suffix|>", "<|fim_pad|>",
            "<|repo_name|>", "<|file_sep|>", "<tool_response>", "</tool_response>",
            "<think>", "</think>", "<|audio_start|>", "<|audio_end|>", "<tts_pad>",
            "<tts_text_bos>", "<tts_text_eod>", "<tts_text_bos_single>", "<|audio_pad|>"
        ];
        return active.Concat(Enumerable.Range(248077, 243).Select(id => $"[PAD{id}]")).ToArray();
    }

    private static LocalEditRequest Request(string source = " source \r\n", string instruction = " rewrite ",
        string modelPath = @"C:\models\fixture.gguf", long expectedBytes = 7,
        LocalEditTemplateProfileId profile = LocalEditTemplateProfileId.SyntheticFixture) =>
        new(Guid.NewGuid(), Guid.NewGuid(), source, instruction,
            new LocalEditModelSpec(modelPath, expectedBytes, ModelHex, profile));

    private static void FeedSuccess(FakeLocalEditAttemptOwner owner, LocalEditRequest request, string text, bool completeReads = true)
    {
        var candidate = LocalEditWire.EncodeCandidate(request.SessionId, request.AttemptId, text, 7, Model, Template,
            LocalEditTemplateProfileId.SyntheticFixture, 8, 3, LocalEditFinishReason.EndOfGeneration,
            LocalEditDevice.Cpu, LocalEditDevice.Unverified);
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        owner.Stream.Feed(
            LocalEditWire.EncodeHello(request.SessionId, request.AttemptId, Engine, Build),
            candidate,
            LocalEditWire.EncodeEnd(request.SessionId, request.AttemptId, LocalEditEndOutcome.Candidate,
                checked((uint)System.Text.Encoding.UTF8.GetByteCount(text)), hash, 0));
        if (completeReads) owner.Stream.CompleteReads();
    }

    private static object GetFactory(LocalEditProvider provider) =>
        typeof(LocalEditProvider).GetField("_factory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;

    private static Task GetCleanupJoined(LocalEditProvider provider)
    {
        var active = typeof(LocalEditProvider).GetField("_active",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;
        return (Task)active.GetType().GetField("CleanupJoined",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(active)!;
    }

    private static string ReadWireText(byte[] bytes, ref int offset)
    {
        var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)));
        offset += 4;
        var value = new System.Text.UTF8Encoding(false, true).GetString(bytes, offset, length);
        offset += length;
        return value;
    }
}
