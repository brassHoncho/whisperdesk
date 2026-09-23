using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

public sealed class ClientDeadlineTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    [Fact]
    public async Task Startup_has_one_total_five_second_budget_across_verification_and_hello()
    {
        var time = new ManualClock(); var f = new ClientFixture();
        var release = Signals.New(); var hello = Signals.New();
        f.Lease.Verify = _ => release.Task;
        f.Pipe.Stream.Reply = r => { hello.TrySetResult(); return Task.FromResult<VadMessage?>(null); };
        var client = f.Client(time); var open = client.TryOpenAsync(Guid.NewGuid());
        await time.TimerCreated(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromMilliseconds(4900)); release.SetResult();
        await hello.Task.WaitAsync(Limit); time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(VadClientStatus.TimedOut, (await open.WaitAsync(Limit)).Status);
        client.RequestShutdown(); f.Retire(); await client.RetirementConfirmed.WaitAsync(Limit);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inference_deadline_or_cancel_wins_over_a_late_ignoring_result(bool cancel)
    {
        var time = new ManualClock(); var f = new ClientFixture(); var client = f.Client(time);
        var opened = await client.TryOpenAsync(Guid.NewGuid()); Assert.Equal(VadClientStatus.Opened, opened.Status);
        await time.TimerCreated(TimeSpan.FromSeconds(5));
        f.Pipe.Stream.IgnoreCancellation = true; f.Pipe.Stream.IgnoreDispose = true;
        var release = Signals.New();
        f.Pipe.Stream.Reply = async r => { await release.Task; return PeerStream.NormalReply(r); };
        using var stop = new CancellationTokenSource();
        var result = opened.Session!.PredictAsync(new float[512], 512, stop.Token);
        await time.TimerCreated(TimeSpan.FromMilliseconds(500)); await f.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);
        if (cancel) stop.Cancel();
        time.Advance(TimeSpan.FromMilliseconds(500));
        var failed = await result.WaitAsync(Limit);
        Assert.Equal(cancel ? VadClientStatus.Cancelled : VadClientStatus.TimedOut, failed.Status); Assert.Null(failed.Probability);
        client.RequestShutdown(); f.Retire(); Assert.False(client.RetirementConfirmed.IsCompleted);
        release.SetResult(); await client.RetirementConfirmed.WaitAsync(Limit);
    }
    [Fact]
    public async Task Terminal_budget_covers_both_end_and_shutdown_without_reset()
    {
        var time = new ManualClock(); var f = new ClientFixture(); var client = f.Client(time);
        var opened = await client.TryOpenAsync(Guid.NewGuid()); Assert.Equal(VadClientStatus.Opened, opened.Status);
        await time.TimerCreated(TimeSpan.FromSeconds(5));
        var endSeen = Signals.New(); var endRelease = Signals.New(); var shutdownSeen = Signals.New();
        f.Pipe.Stream.Reply = async r =>
        {
            if (r.Kind == VadMessageKind.End) { endSeen.SetResult(); await endRelease.Task; return PeerStream.NormalReply(r); }
            shutdownSeen.SetResult(); return null;
        };
        var end = opened.Session!.EndAsync(); await time.TimerCreated(TimeSpan.FromSeconds(2));
        await endSeen.Task.WaitAsync(Limit); time.Advance(TimeSpan.FromMilliseconds(1900)); endRelease.SetResult();
        await shutdownSeen.Task.WaitAsync(Limit); time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(VadClientStatus.TimedOut, await end.WaitAsync(Limit));
        client.RequestShutdown(); f.Retire(); await client.RetirementConfirmed.WaitAsync(Limit);
    }
}
