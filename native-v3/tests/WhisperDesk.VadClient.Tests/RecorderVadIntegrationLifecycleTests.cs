using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationLifecycleTests
{
    [Fact]
    public async Task Enabled_capture_waits_for_real_client_readiness_before_starting_source()
    {
        using var recorderFixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var releaseOpen = Signals.New();
        clientFixture.Lease.Verify = _ => releaseOpen.Task;
        var client = clientFixture.Client();
        await using var recorder = recorderFixture.Create(client);
        try
        {
            var started = recorder.StartAsync(recorderFixture.Request(new RecorderVadOptions(), RecordingOrigin.Button));
            await RecorderVadIntegrationFixture.WaitUntilAsync(() => clientFixture.Creates == 1);

            Assert.Equal(RecorderVadStatus.Initializing, recorder.Snapshot.VadStatus);
            Assert.Equal(0, recorderFixture.Source.Starts);
            Assert.False(started.IsCompleted);

            releaseOpen.TrySetResult();
            await started.WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(1, recorderFixture.Source.Starts);
            Assert.Equal(RecorderVadStatus.Active, recorder.Snapshot.VadStatus);

            recorderFixture.Source.Emit(new float[512]);
            await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.False(client.ObserveCurrentRetirementAsync().IsCompleted);

            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
            var nextLease = new FakeLease();
            var nextPipe = new FakePipe();
            var nextChild = new FakeChild();
            clientFixture.LeaseFactory = () => nextLease;
            clientFixture.PipeFactory = () => nextPipe;
            clientFixture.ChildFactory = () => nextChild;
            var reopened = await client.TryOpenAsync(Guid.NewGuid());
            Assert.Equal(VadClientStatus.Opened, reopened.Status);
            Assert.Equal(VadClientStatus.Succeeded, await reopened.Session!.EndAsync());
            nextChild.Exit.TrySetResult(new OwnedParentExit(0));
            nextChild.Retired.TrySetResult(OwnedProcessRetirement.Create(OwnedRetirementKind.CreatedChildTreeExited));
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
        finally
        {
            releaseOpen.TrySetResult();
            clientFixture.Retire();
            await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Enabled_request_without_client_records_manually_and_reports_unavailable()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        await using var recorder = new LiveRecorderCoordinator(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => { fixture.Saves++; return Task.CompletedTask; });

        await recorder.StartAsync(fixture.Request(new RecorderVadOptions(), RecordingOrigin.Toggle));
        Assert.Equal(RecorderVadStatus.Unavailable, recorder.Snapshot.VadStatus);
        fixture.Source.Emit([0.01f, -0.01f]);
        await recorder.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.Equal(RecorderCompletionReason.None, recorder.Snapshot.CompletionReason);
        Assert.Equal(1, fixture.Provider.FileCalls);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task Cancellation_while_vad_is_opening_resolves_start_and_never_creates_source_or_spool()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        clientFixture.Lease.Verify = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        var client = clientFixture.Client();
        await using var recorder = fixture.Create(client);

        var start = recorder.StartAsync(fixture.Request(new RecorderVadOptions()));
        await RecorderVadIntegrationFixture.WaitUntilAsync(() => clientFixture.Creates == 1);
        var cancel = recorder.CancelAsync();
        await Task.WhenAll(start, cancel).WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(0, fixture.Source.Starts);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Empty(System.IO.Directory.GetFiles(fixture.Directory));
        await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        clientFixture.Retire();
    }
}
