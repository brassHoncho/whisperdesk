using System.Text;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class HarperLspClientTests
{
    [Fact]
    public void StrictFrameParserAcceptsOneLengthAndRejectsDuplicateOrTransferEncoding()
    {
        const string body = "{\"jsonrpc\":\"2.0\",\"method\":\"x\"}";
        Assert.Equal(body, HarperLspClient.ParseFrameForTest(Frame(body, "Content-Length")));
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(
            Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}")));
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(
            Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nTransfer-Encoding: chunked\r\n\r\n{body}")));
    }

    [Fact]
    public void StrictFrameParserRejectsMalformedUtf8DuplicateMembersAndDeepJson()
    {
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(
            new byte[] { (byte)'C',(byte)'o',(byte)'n',(byte)'t',(byte)'e',(byte)'n',(byte)'t',(byte)'-',(byte)'L',(byte)'e',(byte)'n',(byte)'g',(byte)'t',(byte)'h',(byte)':',(byte)' ',(byte)'1',(byte)'\r',(byte)'\n',(byte)'\r',(byte)'\n',0xff }));
        const string duplicate = "{\"jsonrpc\":\"2.0\",\"method\":\"x\",\"method\":\"y\"}";
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(Frame(duplicate, "Content-Length")));
        var nested = new string('[', HarperLspClient.MaximumJsonDepth + 1) + "0" + new string(']', HarperLspClient.MaximumJsonDepth + 1);
        var json = $"{{\"jsonrpc\":\"2.0\",\"method\":\"x\",\"params\":{nested}}}";
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(Frame(json, "Content-Length")));
    }

    [Fact]
    public void BodyAndHeaderCapsAreEnforcedBeforeParsing()
    {
        var oversizedHeader = "X: " + new string('a', HarperLspClient.MaximumHeaderBytes) + "\r\n\r\n{}";
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(Encoding.ASCII.GetBytes(oversizedHeader)));
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseFrameForTest(
            Encoding.ASCII.GetBytes($"Content-Length: {HarperLspClient.MaximumBodyBytes + 1}\r\n\r\n")));
    }

    [Fact]
    public void ProductionTransportBudgetAcceptsExactExchangeAndIdleCapsThenRejectsNext()
    {
        var frames = new HarperTransportBudget();
        frames.BeginExchange();
        for (var index = 0; index < HarperLspClient.MaximumFramesPerExchange; index++) frames.CountIncoming(1);
        Assert.Throws<HarperProtocolException>(() => frames.CountIncoming(1));

        var bytes = new HarperTransportBudget();
        bytes.BeginExchange();
        bytes.CountOutgoing(HarperLspClient.MaximumExchangeBytes);
        Assert.Throws<HarperProtocolException>(() => bytes.CountOutgoing(1));

        var idleFrames = new HarperTransportBudget();
        for (var index = 0; index < HarperLspClient.MaximumIdleStdoutFrames; index++) idleFrames.CountIncoming(1);
        Assert.Throws<HarperProtocolException>(() => idleFrames.CountIncoming(1));

        var idleBytes = new HarperTransportBudget();
        idleBytes.CountIncoming(HarperLspClient.MaximumIdleStdoutBytes);
        Assert.Throws<HarperProtocolException>(() => idleBytes.CountIncoming(1));

        var cumulative = new HarperTransportBudget();
        cumulative.BeginExchange();
        cumulative.CountOutgoing(HarperLspClient.MaximumExchangeBytes / 2);
        cumulative.CountIncoming(HarperLspClient.MaximumExchangeBytes / 2);
        Assert.Throws<HarperProtocolException>(() => cumulative.CountIncoming(1));
    }

    [Fact]
    public void ProductionServerIdParserAcceptsExactBoundsAndRejectsCapPlusOne()
    {
        using var numeric = JsonDocument.Parse("0");
        using var maximumNumeric = JsonDocument.Parse(long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var tooLargeNumeric = JsonDocument.Parse("9223372036854775808");
        using var text = JsonDocument.Parse("\"" + new string('a', 128) + "\"");
        using var tooLong = JsonDocument.Parse("\"" + new string('a', 129) + "\"");
        using var negative = JsonDocument.Parse("-1");

        Assert.Equal(0L, HarperLspClient.ParseServerId(numeric.RootElement));
        Assert.Equal(long.MaxValue, HarperLspClient.ParseServerId(maximumNumeric.RootElement));
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseServerId(tooLargeNumeric.RootElement));
        Assert.Equal(new string('a', 128), HarperLspClient.ParseServerId(text.RootElement));
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseServerId(tooLong.RootElement));
        Assert.Throws<HarperProtocolException>(() => HarperLspClient.ParseServerId(negative.RootElement));
    }

    [Fact]
    public async Task ProductionFrameReaderAcceptsExactHeaderAndBodyCapsAndRejectsCapPlusOne()
    {
        const string minimal = "{\"jsonrpc\":\"2.0\",\"method\":\"x\"}";
        await using (var exactHeader = new MemoryStream(PaddedHeaderFrame(minimal, HarperLspClient.MaximumHeaderBytes)))
        {
            using var read = (await HarperFrameReader.ReadAsync(exactHeader, default)).Message;
            Assert.Equal("x", read.RootElement.GetProperty("method").GetString());
        }
        await using (var oversizedHeader = new MemoryStream(PaddedHeaderFrame(minimal, HarperLspClient.MaximumHeaderBytes + 1)))
            await Assert.ThrowsAsync<HarperProtocolException>(async () => await HarperFrameReader.ReadAsync(oversizedHeader, default));

        var minimalBytes = Encoding.UTF8.GetBytes(minimal);
        var exactBody = minimalBytes.Concat(Enumerable.Repeat((byte)' ',
            HarperLspClient.MaximumBodyBytes - minimalBytes.Length)).ToArray();
        await using (var exactBodyStream = new MemoryStream(Frame(exactBody)))
        {
            using var read = (await HarperFrameReader.ReadAsync(exactBodyStream, default)).Message;
            Assert.Equal("x", read.RootElement.GetProperty("method").GetString());
        }
        var oversizedBodyBytes = minimalBytes.Concat(Enumerable.Repeat((byte)' ',
            HarperLspClient.MaximumBodyBytes + 1 - minimalBytes.Length)).ToArray();
        await using (var oversizedBody = new MemoryStream(Frame(oversizedBodyBytes)))
            await Assert.ThrowsAsync<HarperProtocolException>(async () => await HarperFrameReader.ReadAsync(oversizedBody, default));
    }

    [Fact]
    public async Task ProductionFrameReaderAcceptsExactJsonDepthAndRejectsCapPlusOne()
    {
        var exact = NestedMessage(HarperLspClient.MaximumJsonDepth - 1);
        var tooDeep = NestedMessage(HarperLspClient.MaximumJsonDepth);

        await using (var exactStream = new MemoryStream(Frame(Encoding.UTF8.GetBytes(exact))))
        {
            using var read = (await HarperFrameReader.ReadAsync(exactStream, default)).Message;
            Assert.Equal("x", read.RootElement.GetProperty("method").GetString());
        }
        await using (var tooDeepStream = new MemoryStream(Frame(Encoding.UTF8.GetBytes(tooDeep))))
            await Assert.ThrowsAsync<HarperProtocolException>(async () => await HarperFrameReader.ReadAsync(tooDeepStream, default));
    }

    [Fact]
    public async Task ProductionWritePathCancelsABlockedWriteWithoutPublishingARequest()
    {
        var input = new BlockingWriteStream();
        var output = new BlockingReadStream();
        using var client = new HarperLspClient(input, output,
            new HarperPrivateConfiguration("user", "workspace", "files", "ignored"));
        using var cancellation = new CancellationTokenSource();
        var initialize = client.InitializeAsync(cancellation.Token);
        await input.Entered.Task;

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialize);
        Assert.Equal(0, input.CompletedWrites);
    }

    private static byte[] Frame(string body, string headerName)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        return Encoding.ASCII.GetBytes($"{headerName}: {bytes.Length}\r\n\r\n").Concat(bytes).ToArray();
    }

    private static byte[] Frame(byte[] body) =>
        Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n").Concat(body).ToArray();

    private static byte[] PaddedHeaderFrame(string body, int headerBytes)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var prefix = $"Content-Length: {bodyBytes.Length}";
        var spaces = headerBytes - Encoding.ASCII.GetByteCount(prefix) - 4;
        Assert.True(spaces >= 0);
        return Encoding.ASCII.GetBytes(prefix + new string(' ', spaces) + "\r\n\r\n")
            .Concat(bodyBytes).ToArray();
    }

    private static string NestedMessage(int depth) =>
        $"{{\"jsonrpc\":\"2.0\",\"method\":\"x\",\"params\":{new string('[', depth)}0{new string(']', depth)}}}";

    private sealed class BlockingWriteStream : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CompletedWrites { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            CompletedWrites++;
        }
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(static _ => 0,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
    }
}
