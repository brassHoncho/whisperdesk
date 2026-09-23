using System.Buffers.Binary;
using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

public sealed class ClientFailureTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    [Theory]
    [InlineData("lease")]
    [InlineData("pipe")]
    [InlineData("child")]
    public async Task Throwing_release_is_once_and_permanently_unconfirmed(string resource)
    {
        var f = new ClientFixture(); var released = Signals.New();
        void Fail() { released.SetResult(); throw new IOException("private path"); }
        if (resource == "lease") f.Lease.Releasing = Fail;
        if (resource == "pipe") f.Pipe.Releasing = Fail;
        if (resource == "child") f.Child.Releasing = () => { Fail(); return ValueTask.CompletedTask; };
        var client = f.Client(); var open = await client.TryOpenAsync(Guid.NewGuid()); Assert.Equal(VadClientStatus.Opened, open.Status);
        open.Session!.RequestAbort(); f.Retire(); await released.Task.WaitAsync(Limit);
        Assert.Equal(VadClientStatus.RetirementPending, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        client.RequestShutdown(); open.Session.RequestAbort(); Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero));
        Assert.Equal(1, resource == "lease" ? f.Lease.Releases : resource == "pipe" ? f.Pipe.Releases : f.Child.Releases);
    }
    [Theory]
    [InlineData("verify")]
    [InlineData("recheck")]
    public async Task Failed_admission_never_creates_child_and_releases_partial_lease(string phase)
    {
        var f = new ClientFixture(); var childCreated = false;
        f.ChildFactory = () => { childCreated = true; return f.Child; };
        if (phase == "verify") f.Lease.Verify = _ => Task.FromException(new IOException());
        else f.Lease.Rechecking = () => throw new IOException();
        var client = f.Client(); Assert.Equal(VadClientStatus.Unavailable, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        client.RequestShutdown(); Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.False(childCreated); Assert.Equal(1, f.Lease.Releases);
    }
    [Theory]
    [InlineData("ready-hash")]
    [InlineData("ready-request")]
    [InlineData("ready-session")]
    [InlineData("ready-eof")]
    public async Task Bad_ready_is_rejected_before_start_or_audio(string fault)
    {
        var f = new ClientFixture();
        f.Pipe.Stream.Reply = r =>
        {
            if (fault == "ready-eof") f.Pipe.Stream.Eof();
            else
            {
                var body = VadWire.Encode(PeerStream.NormalReply(r)); var frame = new byte[body.Length + 4];
                BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length); body.CopyTo(frame, 4);
                frame[fault == "ready-hash" ? 40 : fault == "ready-request" ? 12 : 20] ^= 1;
                f.Pipe.Stream.Raw(frame);
            }
            return Task.FromResult<VadMessage?>(null);
        };
        var client = f.Client(); Assert.Equal(VadClientStatus.ProtocolError, (await client.TryOpenAsync(Guid.NewGuid())).Status);
        Assert.Single(f.Pipe.Stream.Requests);
        client.RequestShutdown(); f.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Theory]
    [InlineData("count")]
    [InlineData("bye-request")]
    [InlineData("bye-partial")]
    public async Task Bad_terminal_never_reports_success(string fault)
    {
        var f = new ClientFixture(); var client = f.Client(); var open = await client.TryOpenAsync(Guid.NewGuid());
        Assert.Equal(VadClientStatus.Opened, open.Status);
        f.Pipe.Stream.Reply = r =>
        {
            if (r is VadEndMessage end && fault == "count") return Task.FromResult<VadMessage?>(new VadEndMessage(VadMessageKind.Ended, end.RequestId, end.SessionId, 1));
            if (r.Kind == VadMessageKind.Shutdown && fault == "bye-request") return Task.FromResult<VadMessage?>(new VadSignalMessage(VadMessageKind.Bye, 7, Guid.Empty));
            if (r.Kind == VadMessageKind.Shutdown && fault == "bye-partial") { f.Pipe.Stream.Raw([32, 0, 0, 0, 87]); f.Pipe.Stream.Eof(); return Task.FromResult<VadMessage?>(null); }
            return Task.FromResult<VadMessage?>(PeerStream.NormalReply(r));
        };
        Assert.Equal(VadClientStatus.ProtocolError, await open.Session!.EndAsync());
        client.RequestShutdown(); f.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Fact]
    public async Task Retired_owner_admits_exactly_one_successor()
    {
        var first = new ClientFixture(); var second = new ClientFixture(); var current = first;
        var rotating = new RotatingBindings(() => current);
        var client = new IsolatedVadClient(ManifestTests.Approved(), rotating);
        var open = await client.TryOpenAsync(Guid.NewGuid()); Assert.Equal(VadClientStatus.Opened, open.Status);
        open.Session!.RequestAbort(); first.Retire();
        await client.ObserveCurrentRetirementAsync().WaitAsync(Limit);
        current = second;
        var a = client.TryOpenAsync(Guid.NewGuid()); var b = client.TryOpenAsync(Guid.NewGuid());
        var results = await Task.WhenAll(a, b);
        Assert.Single(results, r => r.Status == VadClientStatus.Opened);
        Assert.Single(results, r => r.Status == VadClientStatus.RetirementPending);
        client.RequestShutdown(); second.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.Equal(1, first.Lease.Releases); Assert.Equal(1, second.Lease.Releases);
    }
    private sealed class RotatingBindings(Func<ClientFixture> current) : IVadWindowsBindings
    {
        public IVadRuntimeLease CreateLease(VadRuntimeDescriptor descriptor) => current().CreateLease(descriptor);
        public IVadPipePort CreatePipe() => current().CreatePipe();
        public IVadChildPort CreateChild(VadRuntimeDescriptor descriptor, string pipeName) => current().CreateChild(descriptor, pipeName);
    }
}
