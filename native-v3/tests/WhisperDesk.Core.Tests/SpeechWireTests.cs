using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class SpeechWireTests
{
    [Fact]
    public void SharedNativeAndManagedSchemaFixtures()
    {
        using var fixtures = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "speech-wire.json")));
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var bytes = Encoding.UTF8.GetBytes(fixture.GetProperty("wire").GetString()!);
            if (fixture.GetProperty("valid").GetBoolean()) _ = SpeechWire.Parse(bytes);
            else Assert.Throws<TranscriptionException>(() => SpeechWire.Parse(bytes));
        }
    }
    // A permissive parser, lossy Unicode decoder, or unbounded line reader breaks these tests.
    [Theory]
    [InlineData("{\"version\":1,\"requestId\":1,\"sessionId\":null,\"type\":\"hello\",\"payload\":{}}")]
    public void AcceptsCanonicalEnvelope(string wire) => Assert.Equal("hello", SpeechWire.Parse(Encoding.UTF8.GetBytes(wire)).Type);

    [Theory]
    [InlineData("{\"version\":1,\"ver\\u0073ion\":1,\"requestId\":1,\"sessionId\":null,\"type\":\"hello\",\"payload\":{}}")]
    [InlineData("{\"version\":1.0,\"requestId\":1,\"sessionId\":null,\"type\":\"hello\",\"payload\":{}}")]
    [InlineData("{\"version\":2,\"requestId\":1,\"sessionId\":null,\"type\":\"hello\",\"payload\":{}}")]
    [InlineData("{\"version\":1,\"requestId\":9223372036854775808,\"sessionId\":null,\"type\":\"hello\",\"payload\":{}}")]
    [InlineData("{\"version\":1,\"requestId\":1,\"sessionId\":null,\"type\":\"hello\",\"payload\":{\"extra\":1}}")]
    public void RejectsInvalidSchemaWithoutEchoingPayload(string wire)
    {
        var error = Assert.Throws<TranscriptionException>(() => SpeechWire.Parse(Encoding.UTF8.GetBytes(wire)));
        Assert.Equal(TranscriptionErrorCode.ProviderFailed, error.Code);
        Assert.DoesNotContain(wire, error.Message);
    }

    [Fact]
    public void RejectsInvalidUtf8() => Assert.Throws<TranscriptionException>(() => SpeechWire.Parse([0xff, 0xfe]));

    [Fact]
    public async Task RejectsOversizedUnterminatedFrameBeforeParsing()
    {
        using var input = new MemoryStream(Enumerable.Repeat((byte)' ', 1048577).ToArray());
        await Assert.ThrowsAsync<TranscriptionException>(() => new SpeechWire(input).ReadAsync(default));
    }

    [Fact]
    public async Task RejectsTruncatedFrame()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("{\"version\":1}"));
        await Assert.ThrowsAsync<TranscriptionException>(() => new SpeechWire(input).ReadAsync(default));
    }
}
