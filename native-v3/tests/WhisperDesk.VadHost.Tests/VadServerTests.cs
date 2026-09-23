using WhisperDesk.Vad;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadHost.Tests;

public sealed class VadServerTests
{
    private static readonly Guid Session = Guid.Parse("11111111-2222-3333-4444-555555555555");
    internal static VadIdentityMessage Hello(ulong id = 1) => new(VadMessageKind.Hello, id, Guid.Empty,
        2327524, Convert.FromHexString("1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3"), 16000, 512);
    private static VadSignalMessage Signal(VadMessageKind kind, ulong id, Guid? session = null) => new(kind, id, session ?? Session);
    private static VadInferMessage Infer(ulong id, ulong sequence = 0, ushort count = 512, Guid? session = null)
        => new(id, session ?? Session, sequence, sequence * 512, count, new float[512]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealActorEchoesWindowsAndTerminatesOnce(bool cancel)
    {
        using var stream = await Conversation.Create(Hello(), Signal(VadMessageKind.Start, 2), Infer(3), Infer(4, 1, 17),
            cancel ? Signal(VadMessageKind.Cancel, 5) : new VadEndMessage(VadMessageKind.End, 5, Session, 529),
            Signal(VadMessageKind.Shutdown, 6, Guid.Empty));
        var adapter = new Adapter();
        Assert.Equal(0, await VadServer.RunAsync(stream, () => true, () => adapter));
        var replies = await stream.Replies();
        Assert.Equal(new[] { VadMessageKind.Ready, VadMessageKind.Started, VadMessageKind.Result, VadMessageKind.Result,
            cancel ? VadMessageKind.Cancelled : VadMessageKind.Ended, VadMessageKind.Bye }, replies.Select(r => r.Kind));
        Assert.Equal(new ulong[] { 1, 2, 3, 4, 5, 6 }, replies.Select(r => r.RequestId));
        var result = Assert.IsType<VadResultMessage>(replies[3]);
        Assert.Equal(Session, result.SessionId); Assert.Equal(1ul, result.FrameSequence);
        Assert.Equal(512ul, result.SampleOffset); Assert.Equal((ushort)17, result.RealSamples); Assert.Equal(.25f, result.Probability);
        if (!cancel) Assert.Equal(529ul, Assert.IsType<VadEndMessage>(replies[4]).RealSampleCount);
        Assert.Equal(new[] { "reset", "predict:512", "predict:512", "dispose" }, adapter.Events);
    }

    [Fact]
    public async Task ZeroInputEndDoesNotInventInference()
    {
        using var stream = await Conversation.Create(Hello(), Signal(VadMessageKind.Start, 2),
            new VadEndMessage(VadMessageKind.End, 3, Session, 0), Signal(VadMessageKind.Shutdown, 4, Guid.Empty));
        var adapter = new Adapter();
        Assert.Equal(0, await VadServer.RunAsync(stream, () => true, () => adapter));
        Assert.Equal(new[] { "reset", "dispose" }, adapter.Events);
    }

    [Fact]
    public async Task ReadyMayShutdownWithoutStarting()
    {
        using var stream = await Conversation.Create(Hello(), Signal(VadMessageKind.Shutdown, 2, Guid.Empty));
        var adapter = new Adapter();
        Assert.Equal(0, await VadServer.RunAsync(stream, () => true, () => adapter));
        Assert.Equal(new[] { "dispose" }, adapter.Events);
    }

    [Theory]
    [InlineData("replay")][InlineData("gap")][InlineData("overflow")][InlineData("session")]
    [InlineData("sequence")][InlineData("direction")][InlineData("end-count")][InlineData("partial")][InlineData("second-start")]
    public async Task StateViolationsReturnCorrelatedProtocolErrorAndStop(string violation)
    {
        var messages = new List<VadMessage> { Hello(), Signal(VadMessageKind.Start, 2) };
        VadMessage bad = violation switch
        {
            "replay" => Infer(2), "gap" => Infer(4), "overflow" => Infer(ulong.MaxValue),
            "session" => Infer(3, session: Guid.NewGuid()), "sequence" => Infer(3, 1),
            "direction" => Signal(VadMessageKind.Started, 3),
            "end-count" => new VadEndMessage(VadMessageKind.End, 3, Session, 1),
            "partial" => Infer(4, 1), "second-start" => Signal(VadMessageKind.Start, 4), _ => throw new Exception()
        };
        if (violation == "partial") messages.Add(Infer(3, count: 1));
        if (violation == "second-start") messages.Add(Signal(VadMessageKind.Cancel, 3));
        messages.Add(bad);
        using var stream = await Conversation.Create(messages.ToArray());
        var adapter = new Adapter();
        Assert.NotEqual(0, await VadServer.RunAsync(stream, () => true, () => adapter));
        var error = Assert.IsType<VadErrorMessage>((await stream.Replies()).Last());
        Assert.Equal(VadErrorCode.ProtocolError, error.Code); Assert.Equal(bad.RequestId, error.RequestId); Assert.Equal(bad.SessionId, error.SessionId);
        Assert.Equal(1, adapter.Events.Count(e => e == "dispose"));
    }

    [Fact]
    public async Task AuthenticationFailureDoesNotReadHelloOrOpenNativeSession()
    {
        using var stream = await Conversation.Create(Hello());
        var opened = false;
        Assert.NotEqual(0, await VadServer.RunAsync(stream, () => false, () => { opened = true; return new Adapter(); }));
        Assert.False(opened); Assert.Equal(0, stream.Input.Position); Assert.Empty(await stream.Replies());
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task MissingOrWrongHelloNeverInitializes(bool wrong)
    {
        using var stream = await Conversation.Create(wrong ? new[] { Signal(VadMessageKind.Start, 1) } : Array.Empty<VadMessage>());
        var opened = false;
        Assert.NotEqual(0, await VadServer.RunAsync(stream, () => true, () => { opened = true; return new Adapter(); }));
        Assert.False(opened);
        if (wrong) Assert.Equal(VadErrorCode.ProtocolError, Assert.IsType<VadErrorMessage>((await stream.Replies()).Single()).Code);
    }

    internal sealed class Adapter : IVadProbabilitySession
    {
        internal List<string> Events { get; } = [];
        public float Predict(ReadOnlySpan<float> samples) { Events.Add("predict:" + samples.Length); return .25f; }
        public void Reset() => Events.Add("reset");
        public void Dispose() => Events.Add("dispose");
    }

    [Theory]
    [InlineData("open")][InlineData("reset")][InlineData("infer")][InlineData("nonfinite")][InlineData("range")]
    public async Task NativeBoundaryFailuresReturnOnlyKnownEnumAndDisposeOnce(string failure)
    {
        using var stream = await Conversation.Create(Hello(), Signal(VadMessageKind.Start, 2), Infer(3));
        var adapter = new FaultAdapter(failure);
        Assert.NotEqual(0, await VadServer.RunAsync(stream, () => true, () => failure == "open" ? throw new InvalidOperationException("sensitive-path") : adapter));
        var reply = Assert.IsType<VadErrorMessage>((await stream.Replies()).Last());
        Assert.Equal(failure == "open" ? VadErrorCode.RuntimeUnavailable : VadErrorCode.InferenceFailed, reply.Code);
        Assert.Equal(failure == "open" ? 0 : 1, adapter.Disposals);
        Assert.DoesNotContain("sensitive", System.Text.Encoding.UTF8.GetString(stream.Output.ToArray()));
    }

    [Theory]
    [InlineData(0)][InlineData(1)][InlineData(3)][InlineData(10)]
    public async Task EofOrTruncationAfterReadyIsFailureWithNoStaleCorrelation(int bytes)
    {
        using var stream = await Conversation.Create(Hello());
        stream.Input.Position = stream.Input.Length;
        var trailing = new MemoryStream(); await VadWireStream.WriteAsync(trailing, Signal(VadMessageKind.Start, 2));
        stream.Input.Write(trailing.ToArray(), 0, bytes); stream.Input.Position = 0;
        var adapter = new Adapter();
        Assert.NotEqual(0, await VadServer.RunAsync(stream, () => true, () => adapter));
        Assert.Equal(VadMessageKind.Ready, Assert.Single(await stream.Replies()).Kind);
        Assert.Equal(new[] { "dispose" }, adapter.Events);
    }

    [Fact]
    public async Task ABlockedInferenceIsNotDisposedConcurrently()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        using var stream = await Conversation.Create(Hello(), Signal(VadMessageKind.Start, 2), Infer(3));
        var adapter = new BlockingAdapter(entered, release);
        var running = Task.Run(() => VadServer.RunAsync(stream, () => true, () => adapter));
        try { Assert.True(entered.Wait(TimeSpan.FromSeconds(3))); Assert.Equal(0, adapter.Disposals); }
        finally { release.Set(); }
        Assert.NotEqual(0, await running.WaitAsync(TimeSpan.FromSeconds(3))); Assert.Equal(1, adapter.Disposals);
    }

    private sealed class FaultAdapter(string failure) : IVadProbabilitySession
    {
        internal int Disposals;
        public void Reset() { if (failure == "reset") throw new InvalidOperationException("sensitive-path"); }
        public float Predict(ReadOnlySpan<float> samples) => failure switch { "infer" => throw new InvalidOperationException("sensitive-audio"), "nonfinite" => float.NaN, "range" => 2, _ => .2f };
        public void Dispose() => Disposals++;
    }
    private sealed class BlockingAdapter(ManualResetEventSlim entered, ManualResetEventSlim release) : IVadProbabilitySession
    {
        internal int Disposals;
        public void Reset() { }
        public float Predict(ReadOnlySpan<float> samples) { entered.Set(); release.Wait(); return .2f; }
        public void Dispose() => Disposals++;
    }

    internal sealed class Conversation : Stream
    {
        internal bool FailWrites;
        internal int WriteAttempts;
        internal MemoryStream Input { get; } = new();
        internal MemoryStream Output { get; } = new();
        internal static async Task<Conversation> Create(params VadMessage[] messages)
        {
            var result = new Conversation();
            foreach (var message in messages) await VadWireStream.WriteAsync(result.Input, message);
            result.Input.Position = 0; return result;
        }
        internal async Task<List<VadMessage>> Replies()
        {
            Output.Position = 0; var replies = new List<VadMessage>();
            while (await VadWireStream.ReadAsync(Output) is { } message) replies.Add(message);
            return replies;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => Input.ReadAsync(buffer, token);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            WriteAttempts++;
            return FailWrites ? ValueTask.FromException(new IOException("synthetic write failure")) : Output.WriteAsync(buffer, token);
        }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { Input.Dispose(); Output.Dispose(); } base.Dispose(disposing); }
    }

    [Fact]
    public async Task WriteFailureRetiresFramingWithoutAttemptingAnotherFrame()
    {
        using var stream = await Conversation.Create(Hello());
        stream.FailWrites = true;
        var adapter = new Adapter();
        Assert.NotEqual(0, await VadServer.RunAsync(stream, () => true, () => adapter));
        Assert.Equal(1, stream.WriteAttempts); Assert.Equal(new[] { "dispose" }, adapter.Events);
    }
}
