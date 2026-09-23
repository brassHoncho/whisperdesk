using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

public sealed class ClientLifecycleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    [Fact]
    public async Task Returned_retirement_survives_a_throwing_parent_exit_getter()
    {
        var f = new ClientFixture();
        f.Child.ExitGetter = () => throw new IOException("synthetic parent-exit accessor failure");
        var client = f.Client();
        Assert.Equal(VadClientStatus.Unavailable, (await client.TryOpenAsync(Guid.NewGuid()).WaitAsync(Limit)).Status);
        client.RequestShutdown();
        Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
        Assert.Equal(0, f.Child.Releases); Assert.Equal(0, f.Lease.Releases);
        f.Child.Retired.SetResult(OwnedProcessRetirement.Create(OwnedRetirementKind.NoChildCreated));
        Assert.True(await client.ObserveShutdownAsync(Limit));
        client.RequestShutdown();
        Assert.Equal(1, f.Child.Releases); Assert.Equal(1, f.Pipe.Releases); Assert.Equal(1, f.Lease.Releases);
    }
    [Theory]
    [InlineData("retirement")]
    [InlineData("parent-exit")]
    public async Task Nonreturning_lifecycle_getter_keeps_resources_owned_after_logical_cancel(string accessor)
    {
        var f = new ClientFixture(); var entered = Signals.New(); using var release = new ManualResetEventSlim();
        void Block() { entered.SetResult(); if (!release.Wait(Limit)) throw new TimeoutException(); }
        if (accessor == "retirement") f.Child.RetirementGetter = () => { Block(); return f.Child.Retired.Task; };
        else f.Child.ExitGetter = () => { Block(); return f.Child.Exit.Task; };
        var client = f.Client(); using var cancellation = new CancellationTokenSource();
        var open = client.TryOpenAsync(Guid.NewGuid(), cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(Limit); cancellation.Cancel();
            Assert.Equal(VadClientStatus.Cancelled, (await open.WaitAsync(Limit)).Status);
            client.RequestShutdown();
            f.Child.Retired.SetResult(OwnedProcessRetirement.Create(OwnedRetirementKind.NoChildCreated));
            Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
            Assert.Equal(0, f.Child.Releases); Assert.Equal(0, f.Lease.Releases);
        }
        finally { release.Set(); }
        Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.Equal(1, f.Child.Releases); Assert.Equal(1, f.Pipe.Releases); Assert.Equal(1, f.Lease.Releases);
    }
    [Fact]
    public async Task Precancel_does_not_allocate_and_shutdown_permanently_closes_admission()
    {
        var f = new ClientFixture(); var client = f.Client();
        Assert.Equal(VadClientStatus.Cancelled, (await client.TryOpenAsync(Guid.NewGuid(), new CancellationToken(true))).Status);
        Assert.Equal(0, f.Creates);
        client.RequestShutdown();
        Assert.Equal(VadClientStatus.Closing, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Fact]
    public async Task Real_handshake_and_end_zero_count_do_not_confuse_bye_with_retirement()
    {
        var f = new ClientFixture(); var client = f.Client();
        var opened = await client.TryOpenAsync(Guid.NewGuid()).WaitAsync(Limit);
        Assert.Equal(VadClientStatus.Opened, opened.Status);
        Assert.Equal(1, f.Pipe.Authenticated);
        Assert.Equal(VadClientStatus.RetirementPending, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        Assert.Equal(VadClientStatus.Succeeded, await opened.Session!.EndAsync());
        Assert.Equal(0UL, Assert.IsType<VadEndMessage>(f.Pipe.Stream.Requests[2]).RealSampleCount);
        Assert.Equal(new ulong[] { 1, 2, 3, 4 }, f.Pipe.Stream.Requests.Select(x => x.RequestId));
        Assert.Equal(VadClientStatus.RetirementPending, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        Assert.Equal(0, f.Lease.Releases);
        client.RequestShutdown(); f.Retire();
        Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.Equal(1, f.Pipe.Releases); Assert.Equal(1, f.Child.Releases); Assert.Equal(1, f.Lease.Releases);
    }
    [Fact]
    public async Task Concurrent_open_is_prompt_while_verification_ignores_cancellation()
    {
        var f = new ClientFixture(); var entered = Signals.New(); var release = Signals.New();
        f.Lease.Verify = _ => { entered.SetResult(); return release.Task; };
        var client = f.Client(); using var cancel = new CancellationTokenSource();
        var pending = client.TryOpenAsync(Guid.NewGuid(), cancel.Token);
        await entered.Task.WaitAsync(Limit);
        Assert.Equal(VadClientStatus.RetirementPending, (await client.TryOpenAsync(Guid.NewGuid()).WaitAsync(Limit)).Status);
        cancel.Cancel();
        Assert.Equal(VadClientStatus.Cancelled, (await pending.WaitAsync(Limit)).Status);
        Assert.Equal(0, f.Lease.Releases);
        client.RequestShutdown(); Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
        release.SetResult(); Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.Equal(1, f.Lease.Releases);
    }
    [Theory]
    [InlineData("lease")]
    [InlineData("pipe")]
    [InlineData("child")]
    public async Task Late_resource_creation_is_owned_after_logical_cancellation(string resource)
    {
        var f = new ClientFixture(); var entered = Signals.New(); using var release = new ManualResetEventSlim();
        void Block() { entered.SetResult(); if (!release.Wait(Limit)) throw new TimeoutException(); }
        if (resource == "lease") f.LeaseFactory = () => { Block(); return f.Lease; };
        if (resource == "pipe") f.PipeFactory = () => { Block(); return f.Pipe; };
        if (resource == "child") f.ChildFactory = () => { Block(); return f.Child; };
        var client = f.Client(); using var cancel = new CancellationTokenSource();
        var pending = client.TryOpenAsync(Guid.NewGuid(), cancel.Token);
        await entered.Task.WaitAsync(Limit); cancel.Cancel();
        Assert.Equal(VadClientStatus.Cancelled, (await pending.WaitAsync(Limit)).Status);
        client.RequestShutdown(); Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
        release.Set(); if (resource == "child") f.Retire();
        Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.Equal(1, f.Lease.Releases);
        Assert.Equal(resource == "lease" ? 0 : 1, f.Pipe.Releases);
        Assert.Equal(resource == "child" ? 1 : 0, f.Child.Releases);
    }
    [Theory]
    [InlineData("start")]
    [InlineData("connect")]
    [InlineData("hello")]
    public async Task Pending_start_connect_and_hello_tasks_remain_owned(string phase)
    {
        var f = new ClientFixture(); var entered = Signals.New(); var release = Signals.New();
        if (phase == "start") f.Child.Start = async _ => { entered.SetResult(); await release.Task; return OwnedProcessStartResult.Started(123); };
        if (phase == "connect") f.Pipe.Connect = _ => { entered.SetResult(); return release.Task; };
        if (phase == "hello") f.Pipe.Stream.Reply = async r => { entered.TrySetResult(); await release.Task; return PeerStream.NormalReply(r); };
        var client = f.Client(); using var cancel = new CancellationTokenSource();
        var pending = client.TryOpenAsync(Guid.NewGuid(), cancel.Token);
        await entered.Task.WaitAsync(Limit); cancel.Cancel();
        Assert.Equal(VadClientStatus.Cancelled, (await pending.WaitAsync(Limit)).Status);
        client.RequestShutdown(); f.Retire();
        Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero)); Assert.Equal(0, f.Lease.Releases);
        release.SetResult(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Theory]
    [InlineData("parent-exit")]
    [InlineData("failed-start")]
    [InlineData("faulted-retirement")]
    public async Task Nonretirement_signals_never_clear_admission(string signal)
    {
        var f = new ClientFixture();
        if (signal == "failed-start") f.Child.Start = _ => Task.FromResult(OwnedProcessStartResult.Failed(OwnedProcessFault.ResumeFailed));
        var client = f.Client(); var opened = await client.TryOpenAsync(Guid.NewGuid()).WaitAsync(Limit);
        Assert.Equal(signal == "failed-start" ? VadClientStatus.Unavailable : VadClientStatus.Opened, opened.Status);
        f.Child.Exit.TrySetResult(new OwnedParentExit(3));
        if (signal == "faulted-retirement") f.Child.Retired.SetException(new IOException("sensitive details"));
        await f.Child.Stopped.Task.WaitAsync(Limit);
        Assert.Equal(VadClientStatus.RetirementPending, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        client.RequestShutdown(); Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
        Assert.Equal(0, f.Lease.Releases);
        if (signal != "faulted-retirement") { f.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit)); }
    }
    [Theory]
    [InlineData("pipe")]
    [InlineData("lease")]
    [InlineData("child")]
    public async Task Blocking_release_never_blocks_logical_abort_or_allows_replacement(string resource)
    {
        var f = new ClientFixture(); var entered = Signals.New(); var release = Signals.New();
        void Block() { entered.SetResult(); release.Task.Wait(Limit); }
        if (resource == "pipe") f.Pipe.Releasing = Block;
        if (resource == "lease") f.Lease.Releasing = Block;
        if (resource == "child") f.Child.Releasing = () => { entered.SetResult(); return new ValueTask(release.Task); };
        var client = f.Client(); var opened = await client.TryOpenAsync(Guid.NewGuid());
        Assert.Equal(VadClientStatus.Opened, opened.Status);
        opened.Session!.RequestAbort(); f.Retire(); await entered.Task.WaitAsync(Limit);
        Assert.Equal(VadClientStatus.RetirementPending, (await client.TryOpenAsync(Guid.NewGuid()).WaitAsync(Limit)).Status);
        client.RequestShutdown(); Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
        release.SetResult(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
}
