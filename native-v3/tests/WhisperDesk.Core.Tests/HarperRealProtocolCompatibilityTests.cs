using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class HarperRealProtocolCompatibilityTests
{
    [Theory]
    [InlineData("fixture-stat-command-exact")]
    [InlineData("fixture-stat-command-unknown")]
    [InlineData("fixture-stat-command-malformed")]
    public async Task OptionalStatisticsCommandsNeverExecuteAndValidEditStillApplies(string fixtureText)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        Assert.Equal(GrammarRuntimeAvailability.Ready,
            (await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "compatibility"), default)).Availability);
        using var lease = owner.TryAcquire("compatibility");
        Assert.NotNull(lease);

        var deadline = checked(TimeProvider.System.GetTimestamp() + TimeProvider.System.TimestampFrequency * 5);
        var result = await lease!.Client.PolishAsync(fixtureText, GrammarLevel.High, deadline, TimeProvider.System, default);

        Assert.True(result.Edits.Applied);
        Assert.StartsWith("x", result.Edits.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fixture-null-version")]
    [InlineData("fixture-absent-version")]
    [InlineData("the the cat")]
    public async Task OrdinaryDiagnosticsAcceptAbsentNullOrOneVersion(string fixtureText)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        Assert.Equal(GrammarRuntimeAvailability.Ready,
            (await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "version-compatibility"), default)).Availability);
        using var lease = owner.TryAcquire("version-compatibility");
        Assert.NotNull(lease);

        var deadline = checked(TimeProvider.System.GetTimestamp() + TimeProvider.System.TimestampFrequency * 5);
        var result = await lease!.Client.PolishAsync(fixtureText, GrammarLevel.High, deadline, TimeProvider.System, default);

        Assert.NotNull(result);
    }

    [Theory]
    [InlineData("fixture-close-nonempty")]
    [InlineData("fixture-close-timeout")]
    public async Task CloseConfirmationMustBeExactlyOneEmptyDiagnosticsPublication(string fixtureText)
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        Assert.Equal(GrammarRuntimeAvailability.Ready,
            (await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "close-compatibility"), default)).Availability);
        using var lease = owner.TryAcquire("close-compatibility");
        Assert.NotNull(lease);

        var deadline = checked(TimeProvider.System.GetTimestamp() + TimeProvider.System.TimestampFrequency / 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        if (fixtureText == "fixture-close-timeout")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                lease!.Client.PolishAsync(fixtureText, GrammarLevel.High, deadline, TimeProvider.System, timeout.Token));
        else
            await Assert.ThrowsAnyAsync<HarperProtocolException>(() =>
                lease!.Client.PolishAsync(fixtureText, GrammarLevel.High, deadline, TimeProvider.System, timeout.Token));
    }

    [Fact]
    public async Task DuplicateCloseClearRetiresClientEvenIfItArrivesAfterFirstRequestCompleted()
    {
        var root = HarperRuntimeOwnerTests.FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(HarperRuntimeOwnerTests.FixtureConfiguration(root, "normal", "duplicate-close"), default);
        using var lease = owner.TryAcquire("duplicate-close");
        Assert.NotNull(lease);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var deadline = TimeProvider.System.GetTimestamp() + TimeProvider.System.TimestampFrequency * 5;
        try { await lease.Client.PolishAsync("fixture-close-duplicate", GrammarLevel.High, deadline, TimeProvider.System, timeout.Token); }
        catch (HarperProtocolException) { }
        // The first acknowledgement may complete before the peer writes its duplicate. In
        // either ordering the reader must reject it and prevent any subsequent document.
        await lease.Client.ReaderSettlement.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<HarperProtocolException>(() =>
            lease.Client.PolishAsync("the the cat", GrammarLevel.High, deadline, TimeProvider.System, timeout.Token));
    }
}
