using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class LocalGrammarPolisherTests
{
    [Fact]
    public async Task ExplicitGrammarOffBypassesAnUnpreparedHarperOwner()
    {
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        var id = Guid.NewGuid();
        var snapshot = new GrammarSnapshot(id, "config", "dictionary", false, GrammarLevel.Medium, [], "en", true);
        var policy = new InsertionPolicySelection(id, InsertionPolicySnapshot.CurrentRulesRevision, 0,
            InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None);
        var request = new GrammarRequest(Guid.NewGuid(), 1, Guid.NewGuid(), id, "original text", snapshot, policy,
            TimeProvider.System.GetTimestamp() + TimeProvider.System.TimestampFrequency);
        var result = await new LocalGrammarPolisher(owner, TimeProvider.System).PolishAsync(request, default);
        Assert.Equal(GrammarOutcome.Bypassed, result.Outcome);
        Assert.Equal(GrammarReason.Disabled, result.Reason);
        Assert.Equal("original text", result.CandidateText);
    }
    [Theory]
    [InlineData(GrammarLevel.Medium, "teh cat", "teh cat", GrammarOutcome.Unchanged)]
    [InlineData(GrammarLevel.High, "teh cat", "the cat", GrammarOutcome.Applied)]
    [InlineData(GrammarLevel.Medium, "the the cat", "the cat", GrammarOutcome.Applied)]
    [InlineData(GrammarLevel.Medium, "i has went", "I have gone", GrammarOutcome.Applied)]
    public async Task ActualClientPipelineAppliesFixtureDiagnosticsUnderRulePolicy(
        GrammarLevel level, string input, string expected, GrammarOutcome outcome)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "revision-A"), default);
        var polisher = new LocalGrammarPolisher(owner, TimeProvider.System);
        var request = Request(level, input, "revision-A");

        var result = await polisher.PolishAsync(request, default);

        request.ValidateResult(result);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(expected, result.CandidateText);
    }

    [Fact]
    public async Task ProtocolCorruptionFailsOpenAndRetiresEpoch()
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "malformed-json", "revision-A"), default);
        var request = Request(GrammarLevel.High, "teh cat", "revision-A");

        var result = await new LocalGrammarPolisher(owner, TimeProvider.System).PolishAsync(request, default);

        Assert.Equal(GrammarOutcome.FailedOpen, result.Outcome);
        Assert.Equal(GrammarReason.ProtocolInvalid, result.Reason);
        Assert.Equal(request.OriginalText, result.CandidateText);
        Assert.Equal(GrammarRuntimeAvailability.Unavailable, owner.GetStatus().Availability);
    }

    [Fact]
    public async Task ConcurrentRequestReturnsBusyWithoutWaiting()
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "blocked-diagnostics", "revision-A"), default);
        var polisher = new LocalGrammarPolisher(owner, TimeProvider.System);
        using var cancellation = new CancellationTokenSource();
        var first = polisher.PolishAsync(Request(GrammarLevel.High, "teh cat", "revision-A"), cancellation.Token);
        await Task.Delay(100);

        var secondRequest = Request(GrammarLevel.High, "teh cat", "revision-A");
        var second = await polisher.PolishAsync(secondRequest, default);

        Assert.Equal(GrammarReason.RuntimeBusy, second.Reason);
        cancellation.Cancel();
        await first;
    }

    [Theory]
    [InlineData("fixture-malformed-utf8", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-duplicate-length", GrammarReason.ResourceLimit)]
    [InlineData("fixture-duplicate-json", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-partial-eof", GrammarReason.ProcessExited)]
    [InlineData("fixture-unexpected-id", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-wrong-version", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-hostile-edit", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-diagnostics-overflow", GrammarReason.ResourceLimit)]
    [InlineData("fixture-actions-overflow", GrammarReason.ResourceLimit)]
    [InlineData("fixture-duplicate-diagnostics", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-config-flood", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-duplicate-empty-diagnostics", GrammarReason.ProtocolInvalid)]
    [InlineData("fixture-duplicate-after-action", GrammarReason.ProtocolInvalid)]
    public async Task ProcessAdversariesFailOpenAndRetire(string input, GrammarReason reason)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "revision-A"), default);
        var request = Request(GrammarLevel.High, input, "revision-A");

        var result = await new LocalGrammarPolisher(owner, TimeProvider.System).PolishAsync(request, default);

        Assert.Equal(GrammarOutcome.FailedOpen, result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(input, result.CandidateText);
        Assert.Equal(GrammarRuntimeAvailability.Unavailable, owner.GetStatus().Availability);
    }

    [Theory]
    [InlineData(GrammarLevel.Medium, "fixture-diagnostics-exact", "fixture-diagnostics-exact", GrammarOutcome.Unchanged)]
    [InlineData(GrammarLevel.High, "fixture-actions-exact", "xixture-actions-exact", GrammarOutcome.Applied)]
    public async Task ProductionPipelineAcceptsExactDiagnosticAndActionCaps(
        GrammarLevel level, string input, string expected, GrammarOutcome outcome)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "revision-A"), default);
        var request = Request(level, input, "revision-A");

        var result = await new LocalGrammarPolisher(owner, TimeProvider.System).PolishAsync(request, default);

        request.ValidateResult(result);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(expected, result.CandidateText);
    }

    [Fact]
    public async Task TwoDocumentsReuseOneReadyProcessAndAcceptBothConfigurationPulls()
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "revision-A"), default);
        var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var processId = lease!.Epoch.Process!.Id;
        lease.Dispose();
        var polisher = new LocalGrammarPolisher(owner, TimeProvider.System);

        var first = await polisher.PolishAsync(Request(GrammarLevel.High, "teh cat", "revision-A"), default);
        var second = await polisher.PolishAsync(Request(GrammarLevel.Medium, "the the cat", "revision-A"), default);
        var reused = owner.TryAcquire("revision-A");

        Assert.Equal(GrammarOutcome.Applied, first.Outcome);
        Assert.Equal("the cat", first.CandidateText);
        Assert.Equal(GrammarOutcome.Applied, second.Outcome);
        Assert.Equal("the cat", second.CandidateText);
        Assert.NotNull(reused);
        Assert.Equal(processId, reused!.Epoch.Process!.Id);
        reused.Dispose();
    }

    [Fact]
    public async Task IdleUnexpectedResponseRetiresTheReadyEpochBeforeAnotherDocument()
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "revision-A"), default);
        var polisher = new LocalGrammarPolisher(owner, TimeProvider.System);
        var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var retirement = lease!.Epoch.RetirementSettledSignal.Task;
        lease.Dispose();

        var first = await polisher.PolishAsync(Request(GrammarLevel.High, "fixture-idle-unexpected-id", "revision-A"), default);
        await retirement;
        var secondRequest = Request(GrammarLevel.High, "teh cat", "revision-A");
        var second = await polisher.PolishAsync(secondRequest, default);

        Assert.Equal(GrammarOutcome.Unchanged, first.Outcome);
        Assert.Equal(GrammarRuntimeAvailability.Unavailable, owner.GetStatus().Availability);
        Assert.Equal(GrammarOutcome.FailedOpen, second.Outcome);
        Assert.Equal(GrammarReason.DictionaryNotReady, second.Reason);
    }

    [Theory]
    [InlineData("fixture-duplicate-after-action")]
    [InlineData("fixture-unexpected-id")]
    public async Task DetectedInvalidMessageCannotLinearizeCandidateBeforeFailurePublication(string input)
    {
        var detected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var hooks = new HarperRuntimeTestHooks
        {
            ClientHooks = new HarperLspClientTestHooks
            {
                BeforeFailurePublication = () =>
                {
                    detected.TrySetResult();
                    release.Wait();
                },
            },
        };
        var owner = new HarperRuntimeOwner(TimeProvider.System, hooks);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(
            HarperRuntimeOwnerTests.FixturePrivateRoot(), "normal", "revision-A"), default);
        using var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var started = TimeProvider.System.GetTimestamp();
        var deadline = checked(started + TimeProvider.System.TimestampFrequency * 5);
        var polish = lease!.Client.PolishAsync(input, GrammarLevel.High,
            deadline, TimeProvider.System, default);

        await detected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await Assert.ThrowsAsync<HarperProtocolException>(() =>
                polish.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            release.Set();
            await owner.DisposeAsync();
        }
    }

    [Fact]
    public async Task BackgroundCleanupBeforePolishErrorHandlingStillReturnsFiniteFailedOpenResult()
    {
        var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(
            HarperRuntimeOwnerTests.FixturePrivateRoot(), "normal", "revision-A"), default);
        var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var settlement = lease!.Epoch.RetirementSettledSignal.Task;
        lease.Dispose();
        var hooks = new LocalGrammarPolisherTestHooks
        {
            BeforeMarkUnusableAsync = () => settlement,
        };
        var request = Request(GrammarLevel.High, "fixture-unexpected-id", "revision-A");

        try
        {
            var result = await new LocalGrammarPolisher(owner, TimeProvider.System, hooks)
                .PolishAsync(request, default).WaitAsync(TimeSpan.FromSeconds(2));

            request.ValidateResult(result);
            Assert.Equal(GrammarOutcome.FailedOpen, result.Outcome);
            Assert.Equal(GrammarReason.ProtocolInvalid, result.Reason);
            Assert.True(settlement.IsCompletedSuccessfully);
        }
        finally
        {
            await owner.DisposeAsync();
        }
    }

    [Fact]
    public async Task StalledDiagnosticsConsumesTheActualSevenHundredFiftyMillisecondAllowance()
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "blocked-diagnostics", "revision-A"), default);
        var started = TimeProvider.System.GetTimestamp();
        var request = Request(GrammarLevel.High, "teh cat", "revision-A", started);

        var result = await new LocalGrammarPolisher(owner, TimeProvider.System).PolishAsync(request, default);

        Assert.Equal(TimeSpan.FromMilliseconds(750),
            TimeProvider.System.GetElapsedTime(started, request.GrammarDeadlineTimestamp));
        Assert.Equal(GrammarOutcome.FailedOpen, result.Outcome);
        Assert.Equal(GrammarReason.BudgetExpired, result.Reason);
        Assert.True(result.CompletedTimestamp >= request.GrammarDeadlineTimestamp);
    }

    [Theory]
    [InlineData("fixture-apply-edit")]
    [InlineData("fixture-execute-command")]
    [InlineData("fixture-wrong-uri")]
    public async Task UnsupportedServerRequestsAreRejectedWithoutLosingTheDocument(string input)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "revision-A"), default);
        var request = Request(GrammarLevel.High, input, "revision-A");

        var result = await new LocalGrammarPolisher(owner, TimeProvider.System).PolishAsync(request, default);

        Assert.Equal(GrammarOutcome.Unchanged, result.Outcome);
        Assert.Equal(input, result.CandidateText);
    }

    [Fact]
    public async Task PreCancelledRequestDoesNotAcquireARuntimeLease()
    {
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var request = Request(GrammarLevel.High, "teh cat", "missing-revision");

        var result = await new LocalGrammarPolisher(owner, TimeProvider.System)
            .PolishAsync(request, cancellation.Token);

        Assert.Equal(GrammarOutcome.Cancelled, result.Outcome);
        Assert.Null(result.CandidateText);
        Assert.Equal(GrammarRuntimeAvailability.Unverified, owner.GetStatus().Availability);
    }

    private static GrammarRequest Request(GrammarLevel level, string text, string revision, long? started = null)
    {
        var id = Guid.NewGuid();
        var snapshot = new GrammarSnapshot(id, "configuration-A", revision, true, level,
            Array.Empty<string>(), "en", settingsValid: true);
        var policy = new InsertionPolicySelection(id, InsertionPolicySnapshot.CurrentRulesRevision, 0,
            InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None);
        var began = started ?? TimeProvider.System.GetTimestamp();
        var allowance = checked((long)Math.Ceiling(
            TimeSpan.FromMilliseconds(750).TotalSeconds * TimeProvider.System.TimestampFrequency));
        return new GrammarRequest(Guid.NewGuid(), 1, Guid.NewGuid(), id, text, snapshot, policy,
            checked(began + allowance));
    }
}
