using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecordingVadLifecycleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Logical_completion_does_not_wait_for_retirement_or_permanently_close_shared_client()
    {
        var fixture = new ClientFixture();
        var client = fixture.Client();
        var first = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        first.Start();
        Assert.Equal(RecordingVadReadiness.Healthy, await first.Readiness.WaitAsync(Limit));
        first.CompleteInput();
        Assert.Equal(RecordingVadTerminalOutcome.Completed, (await first.Completion.WaitAsync(Limit)).TerminalOutcome);
        Assert.False(client.ObserveCurrentRetirementAsync().IsCompleted);

        var blocked = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        blocked.Start();
        Assert.Equal(RecordingVadReadiness.Degraded, await blocked.Readiness.WaitAsync(Limit));
        blocked.CompleteInput();
        Assert.Equal(RecordingVadTerminalOutcome.Degraded, (await blocked.Completion.WaitAsync(Limit)).TerminalOutcome);
        Assert.Equal(1, fixture.Creates);

        fixture.Retire();
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
        var secondLease = new FakeLease();
        var secondPipe = new FakePipe();
        var secondChild = new FakeChild();
        fixture.LeaseFactory = () => secondLease;
        fixture.PipeFactory = () => secondPipe;
        fixture.ChildFactory = () => secondChild;
        var fresh = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        fresh.Start();
        Assert.Equal(RecordingVadReadiness.Healthy, await fresh.Readiness.WaitAsync(Limit));
        fresh.CompleteInput();
        Assert.Equal(RecordingVadTerminalOutcome.Completed, (await fresh.Completion.WaitAsync(Limit)).TerminalOutcome);
        Assert.Equal(2, fixture.Creates);
        secondChild.Exit.TrySetResult(new OwnedParentExit(0));
        secondChild.Retired.TrySetResult(OwnedProcessRetirement.Create(OwnedRetirementKind.CreatedChildTreeExited));
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
    }

    [Fact]
    public async Task Cancellation_during_open_resolves_readiness_and_logical_completion()
    {
        var fixture = new ClientFixture();
        fixture.Lease.Verify = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        var client = fixture.Client();
        var worker = new RecordingVadSession(client, Guid.NewGuid(), RecordingOrigin.Button, new RecorderVadOptions());
        worker.Start();
        await WaitUntilAsync(() => fixture.Creates == 1);

        worker.RequestAbort();

        Assert.Equal(RecordingVadReadiness.Cancelled, await worker.Readiness.WaitAsync(Limit));
        Assert.Equal(RecordingVadTerminalOutcome.Cancelled, (await worker.Completion.WaitAsync(Limit)).TerminalOutcome);
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
        fixture.Retire();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(1, timeout.Token);
    }
}
