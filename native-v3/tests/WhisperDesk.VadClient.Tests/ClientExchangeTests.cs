using System.Buffers.Binary;
using WhisperDesk.Core;
using WhisperDesk.Vad.Protocol;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

public sealed class ClientExchangeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    [Fact]
    public async Task Owns_samples_and_correlation_and_partial_terminal_count()
    {
        var f = new ClientFixture(); var client = f.Client();
        var opened = await client.TryOpenAsync(Guid.Parse("fe5323b6-a253-48df-afd6-5ae421ba092d"));
        Assert.Equal(VadClientStatus.Opened, opened.Status);
        var release = Signals.New();
        f.Pipe.Stream.Reply = async r => { if (r.Kind == VadMessageKind.Infer) await release.Task; return PeerStream.NormalReply(r); };
        var input = new float[512]; input[0] = 0.5f;
        var result = opened.Session!.PredictAsync(input, 512);
        Array.Fill(input, 99f);
        await f.Pipe.Stream.InferSeen.Task.WaitAsync(Limit);
        Assert.Equal(VadClientStatus.Busy, (await opened.Session.PredictAsync(new float[512], 512)).Status);
        var first = Assert.IsType<VadInferMessage>(f.Pipe.Stream.Requests[2]);
        Assert.Equal(0.5f, first.Samples[0]); Assert.Equal(0f, first.Samples[1]);
        Assert.Equal(3UL, first.RequestId); Assert.Equal(0UL, first.FrameSequence); Assert.Equal(0UL, first.SampleOffset);
        release.SetResult(); Assert.Equal(0.25f, (await result).Probability);
        Assert.Equal(VadClientStatus.Succeeded, (await opened.Session.PredictAsync(new float[512], 7)).Status);
        var second = Assert.IsType<VadInferMessage>(f.Pipe.Stream.Requests[3]);
        Assert.Equal(4UL, second.RequestId); Assert.Equal(1UL, second.FrameSequence); Assert.Equal(512UL, second.SampleOffset);
        Assert.Equal(VadClientStatus.InvalidInput, (await opened.Session.PredictAsync(new float[512], 512)).Status);
        Assert.Equal(VadClientStatus.Succeeded, await opened.Session.EndAsync());
        Assert.Equal(519UL, Assert.IsType<VadEndMessage>(f.Pipe.Stream.Requests[4]).RealSampleCount);
        client.RequestShutdown(); f.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Theory]
    [InlineData("length")]
    [InlineData("nan")]
    [InlineData("infinity")]
    [InlineData("padding")]
    [InlineData("zero")]
    [InlineData("oversize")]
    public async Task Invalid_input_never_reaches_wire(string fault)
    {
        var f = new ClientFixture(); var client = f.Client(); var opened = await client.TryOpenAsync(Guid.NewGuid());
        Assert.Equal(VadClientStatus.Opened, opened.Status);
        var samples = new float[fault == "length" ? 511 : 512];
        if (fault == "nan") samples[0] = float.NaN;
        if (fault == "infinity") samples[0] = float.PositiveInfinity;
        if (fault == "padding") samples[511] = 0.1f;
        ushort real = fault == "zero" ? (ushort)0 : fault == "oversize" ? (ushort)513 : (ushort)5;
        Assert.Equal(VadClientStatus.InvalidInput, (await opened.Session!.PredictAsync(samples, real)).Status);
        Assert.Equal(2, f.Pipe.Stream.Requests.Count);
        client.RequestShutdown(); f.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Theory]
    [InlineData("session")]
    [InlineData("request")]
    [InlineData("sequence")]
    [InlineData("offset")]
    [InlineData("count")]
    [InlineData("type")]
    [InlineData("eof")]
    [InlineData("truncated")]
    public async Task Bad_reply_retires_session_without_probability(string fault)
    {
        var f = new ClientFixture(); var client = f.Client(); var opened = await client.TryOpenAsync(Guid.NewGuid());
        Assert.Equal(VadClientStatus.Opened, opened.Status);
        f.Pipe.Stream.Reply = r =>
        {
            var i = Assert.IsType<VadInferMessage>(r);
            VadMessage? reply = new VadResultMessage(fault == "request" ? 7UL : i.RequestId,
                fault == "session" ? Guid.NewGuid() : i.SessionId, 0UL,
                0UL, fault == "count" ? (ushort)511 : (ushort)512, 0.9f);
            if (fault is "sequence" or "offset")
            {
                var body = VadWire.Encode(reply); var frame = new byte[body.Length + 4];
                BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length); body.CopyTo(frame, 4);
                BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(fault == "sequence" ? 36 : 44), fault == "sequence" ? 1UL : 512UL);
                f.Pipe.Stream.Raw(frame); reply = null;
            }
            if (fault == "type") reply = new VadSignalMessage(VadMessageKind.Started, i.RequestId, i.SessionId);
            if (fault is "eof" or "truncated") { if (fault == "truncated") f.Pipe.Stream.Raw([54, 0, 0, 0, 1]); f.Pipe.Stream.Eof(); reply = null; }
            return Task.FromResult(reply);
        };
        var result = await opened.Session!.PredictAsync(new float[512], 512).WaitAsync(Limit);
        Assert.Equal(VadClientStatus.ProtocolError, result.Status); Assert.Null(result.Probability);
        Assert.Equal(VadClientStatus.Closing, (await opened.Session.PredictAsync(new float[512], 512)).Status);
        client.RequestShutdown(); f.Retire(); Assert.True(await client.ObserveShutdownAsync(Limit));
    }
    [Fact]
    public async Task Token_ignoring_late_reply_cannot_publish_or_release_lease_early()
    {
        var f = new ClientFixture(); var client = f.Client(); var opened = await client.TryOpenAsync(Guid.NewGuid());
        Assert.Equal(VadClientStatus.Opened, opened.Status);
        f.Pipe.Stream.IgnoreCancellation = true; f.Pipe.Stream.IgnoreDispose = true;
        var release = Signals.New();
        f.Pipe.Stream.Reply = async r => { await release.Task; return PeerStream.NormalReply(r); };
        using var cancel = new CancellationTokenSource();
        var result = opened.Session!.PredictAsync(new float[512], 512, cancel.Token);
        await f.Pipe.Stream.InferSeen.Task.WaitAsync(Limit); cancel.Cancel();
        var cancelled = await result.WaitAsync(Limit);
        Assert.Equal(VadClientStatus.Cancelled, cancelled.Status); Assert.Null(cancelled.Probability);
        await f.Child.Stopped.Task.WaitAsync(Limit); f.Retire(); client.RequestShutdown();
        Assert.False(await client.ObserveShutdownAsync(TimeSpan.Zero)); Assert.Equal(0, f.Lease.Releases);
        release.SetResult(); Assert.True(await client.ObserveShutdownAsync(Limit));
        Assert.Null(cancelled.Probability); Assert.Equal(1, f.Lease.Releases);
    }
}
