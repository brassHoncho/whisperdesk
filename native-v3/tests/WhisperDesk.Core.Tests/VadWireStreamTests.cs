using System.Buffers.Binary;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.Core.Tests;

public sealed class VadWireStreamTests
{
    private static readonly byte[] StartBody = Convert.FromHexString("5744564401000300080706050403020100112233445566778899AABBCCDDEEFF");
    private static readonly Guid Session = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    // Literal length prefix protects the body-only codec versus framed transport boundary.
    [Fact]
    public async Task WriteProducesExactPrefixAndBodyAndKeepsCallerStreamOpen()
    {
        using var stream = new MemoryStream();
        await VadWireStream.WriteAsync(stream, new VadSignalMessage(VadMessageKind.Start, 0x0102030405060708, Session));
        Assert.Equal(Convert.FromHexString("20000000").Concat(StartBody), stream.ToArray());
        Assert.True(stream.CanWrite);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task FragmentedPrefixAndBodyReadExactlyOneFrame(int fragment)
    {
        using var stream = new FragmentedStream(Frame(StartBody), fragment);
        var message = Assert.IsType<VadSignalMessage>(await VadWireStream.ReadAsync(stream));
        Assert.Equal(VadMessageKind.Start, message.Kind); Assert.Equal(Session, message.SessionId);
        Assert.Equal(0x0102030405060708ul, message.RequestId);
        Assert.Equal(36, stream.Position); Assert.True(stream.CanRead);
        Assert.Null(await VadWireStream.ReadAsync(stream));
    }

    [Fact]
    public async Task ConsecutiveFramesDoNotOverreadEachOther()
    {
        var second = (byte[])StartBody.Clone(); second[6] = 4;
        using var stream = new FragmentedStream(Frame(StartBody).Concat(Frame(second)).ToArray(), 7);
        Assert.Equal(VadMessageKind.Start, (await VadWireStream.ReadAsync(stream))!.Kind);
        Assert.Equal(36, stream.Position);
        Assert.Equal(VadMessageKind.Started, (await VadWireStream.ReadAsync(stream))!.Kind);
        Assert.Equal(72, stream.Position);
        Assert.Null(await VadWireStream.ReadAsync(stream));
    }

    [Fact]
    public async Task OnlyCleanEofBeforeAnyPrefixByteReturnsNull()
    {
        using var stream = new MemoryStream();
        Assert.Null(await VadWireStream.ReadAsync(stream));
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(35)]
    public async Task TruncatedPrefixOrBodyIsAProtocolFailure(int available)
    {
        using var stream = new FragmentedStream(Frame(StartBody)[..available], 1);
        await Assert.ThrowsAsync<VadProtocolException>(() => VadWireStream.ReadAsync(stream).AsTask());
        Assert.True(stream.CanRead);
    }

    // The stream throws on any body access; invalid length must fail before allocating/reading it.
    [Theory]
    [InlineData(0u)]
    [InlineData(31u)]
    [InlineData(8193u)]
    [InlineData(uint.MaxValue)]
    public async Task InvalidLengthPrefixIsRejectedBeforeBodyRead(uint length)
    {
        var prefix = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(prefix, length);
        using var stream = new FragmentedStream(prefix, 1, throwAtEnd: true);
        await Assert.ThrowsAsync<VadProtocolException>(() => VadWireStream.ReadAsync(stream).AsTask());
        Assert.Equal(4, stream.Position); Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task WellBoundedMalformedBodyIsAProtocolFailure()
    {
        var body = (byte[])StartBody.Clone(); body[0] = 0;
        using var stream = new MemoryStream(Frame(body));
        await Assert.ThrowsAsync<VadProtocolException>(() => VadWireStream.ReadAsync(stream).AsTask());
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task InvalidOutgoingMessageWritesNoPrefix()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<VadProtocolException>(() => VadWireStream.WriteAsync(stream,
            new VadSignalMessage(VadMessageKind.Start, 0, Session)).AsTask());
        Assert.Empty(stream.ToArray()); Assert.True(stream.CanWrite);
    }

    [Fact]
    public async Task PrecancelledReadAndWritePropagateCancellationWithoutIo()
    {
        using var source = new CancellationTokenSource(); source.Cancel();
        using var stream = new MemoryStream(Frame(StartBody));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VadWireStream.ReadAsync(stream, source.Token).AsTask());
        Assert.Equal(0, stream.Position);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VadWireStream.WriteAsync(stream,
            new VadSignalMessage(VadMessageKind.Start, 1, Session), source.Token).AsTask());
        Assert.Equal(0, stream.Position); Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task CancellationDuringPendingReadPropagatesAndLeavesStreamOwnedByCaller()
    {
        using var source = new CancellationTokenSource();
        using var stream = new ControlledStream(block: true);
        var pending = VadWireStream.ReadAsync(stream, source.Token).AsTask();
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(stream.Disposed);
    }

    [Fact]
    public async Task CancellationDuringPendingWritePropagatesAndLeavesStreamOwnedByCaller()
    {
        using var source = new CancellationTokenSource();
        using var stream = new ControlledStream(block: true);
        var pending = VadWireStream.WriteAsync(stream, new VadSignalMessage(VadMessageKind.Start, 1, Session), source.Token).AsTask();
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(stream.Disposed);
    }

    [Fact]
    public async Task ReadIoFailureIsNotReclassifiedAsEofOrProtocolFailure()
    {
        using var stream = new ControlledStream(block: false);
        var error = await Assert.ThrowsAsync<IOException>(() => VadWireStream.ReadAsync(stream).AsTask());
        Assert.Same(stream.Failure, error); Assert.False(stream.Disposed);
    }

    [Fact]
    public async Task WriteIoFailurePropagatesWithoutDisposingCallerStream()
    {
        using var stream = new ControlledStream(block: false);
        var error = await Assert.ThrowsAsync<IOException>(() => VadWireStream.WriteAsync(stream,
            new VadSignalMessage(VadMessageKind.Start, 1, Session)).AsTask());
        Assert.Same(stream.Failure, error); Assert.False(stream.Disposed);
    }

    [Fact]
    public async Task BodyReadIoFailureAfterPrefixIsNotReclassified()
    {
        using var stream = new FragmentedStream(Convert.FromHexString("20000000"), 2, throwAtEnd: true);
        await Assert.ThrowsAsync<IOException>(() => VadWireStream.ReadAsync(stream).AsTask());
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task BodyWriteFailureAfterPrefixPropagates()
    {
        using var stream = new FailSecondWriteStream();
        await Assert.ThrowsAsync<IOException>(() => VadWireStream.WriteAsync(stream,
            new VadSignalMessage(VadMessageKind.Start, 1, Session)).AsTask());
        Assert.Equal(Convert.FromHexString("20000000"), stream.ToArray()); Assert.True(stream.CanWrite);
    }

    // Some streams complete an IO without honoring a concurrently requested token.
    // A cancelled operation must not become clean EOF, a decoded message, or successful write.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task CancellationReportedAtReadCompletionCannotBecomeSuccess(bool empty, int cancelAt)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelOnIoCompletionStream(empty ? [] : Frame(StartBody), cancellation, cancelAt);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VadWireStream.ReadAsync(stream, cancellation.Token).AsTask());
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationReportedAtWriteCompletionCannotBecomeSuccess(int cancelAt)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelOnIoCompletionStream([], cancellation, cancelAt);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VadWireStream.WriteAsync(stream,
            new VadSignalMessage(VadMessageKind.Start, 1, Session), cancellation.Token).AsTask());
        Assert.True(stream.CanWrite);
    }

    private static byte[] Frame(byte[] body)
    {
        var framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(framed, (uint)body.Length); body.CopyTo(framed, 4);
        return framed;
    }

    private sealed class FragmentedStream(byte[] bytes, int fragment, bool throwAtEnd = false) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (throwAtEnd && Position == Length) throw new IOException("Synthetic body-read failure.");
            return base.ReadAsync(buffer[..Math.Min(fragment, buffer.Length)], cancellationToken);
        }
    }

    private sealed class ControlledStream(bool block) : Stream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IOException Failure { get; } = new("Synthetic stream failure.");
        internal bool Disposed { get; private set; }
        private async Task WaitAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            if (block) await Task.Delay(Timeout.Infinite, token); else throw Failure;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { await WaitAsync(cancellationToken); return 0; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { await WaitAsync(cancellationToken); }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailSecondWriteStream : MemoryStream
    {
        private int _writes;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writes == 2) throw new IOException("Synthetic body-write failure.");
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class CancelOnIoCompletionStream : MemoryStream
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly int _cancelAt;
        private int _calls;
        internal CancelOnIoCompletionStream(byte[] data, CancellationTokenSource cancellation, int cancelAt)
        {
            Write(data); Position = 0;
            _cancellation = cancellation; _cancelAt = cancelAt;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Read(buffer.Span);
            if (++_calls == _cancelAt) _cancellation.Cancel();
            return ValueTask.FromResult(count);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            if (++_calls == _cancelAt) _cancellation.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
