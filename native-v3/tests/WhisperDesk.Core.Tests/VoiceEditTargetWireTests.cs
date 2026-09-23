using System.Buffers.Binary;
using System.Text;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Core.Tests;

public sealed class VoiceEditTargetWireTests
{
    private static readonly byte[] EmptyToken = new byte[16];
    private static readonly byte[] Token = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();

    [Fact]
    public void RoundTripCopiesTokenAndUnicodePayload()
    {
        var payload = Encoding.UTF8.GetBytes("Résumé 日本語");
        var frame = VoiceEditTargetWire.Encode(VoiceEditTargetOpcode.Apply, 7,
            VoiceEditTargetStatus.Request, Token, payload);
        var decoded = VoiceEditTargetWire.Decode(frame);

        Assert.Equal(VoiceEditTargetOpcode.Apply, decoded.Opcode);
        Assert.Equal((ulong)7, decoded.Sequence);
        Assert.Equal(VoiceEditTargetStatus.Request, decoded.Status);
        Assert.Equal(Token, decoded.Token);
        Assert.Equal(payload, decoded.Payload);
        frame[24] = 0;
        payload[0] = 0;
        Assert.Equal(1, decoded.Token[0]);
        Assert.Equal((byte)'R', decoded.Payload[0]);
    }

    [Fact]
    public void HelloResponseUsesTheCompactBinaryPayload()
    {
        var payload = new byte[13];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, 1234);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(4), 5678);
        payload[12] = 1;
        var decoded = VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Hello, 0, VoiceEditTargetStatus.Ready, Token, payload));
        Assert.Equal(payload, decoded.Payload);
    }

    [Fact]
    public void HelloIsResponseOnlyAndValidatesIdentityFields()
    {
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Hello, 0, VoiceEditTargetStatus.Request, EmptyToken, []));
        foreach (var mutate in new Action<byte[]>[]
        {
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), 0),
            bytes => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48), 0),
            bytes => bytes[56] = 2
        })
        {
            var payload = new byte[13]; BinaryPrimitives.WriteUInt32LittleEndian(payload, 1);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(4), 1);
            var frame = VoiceEditTargetWire.Encode(VoiceEditTargetOpcode.Hello, 0,
                VoiceEditTargetStatus.Ready, Token, payload);
            mutate(frame);
            Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Decode(frame));
        }
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    [InlineData(4, 0)]
    [InlineData(5, 0)]
    [InlineData(6, 0)]
    public void RequestShapesRoundTrip(ushort opcodeValue, ushort statusValue)
    {
        var opcode = (VoiceEditTargetOpcode)opcodeValue;
        var status = (VoiceEditTargetStatus)statusValue;
        var token = opcode == VoiceEditTargetOpcode.Apply || opcode == VoiceEditTargetOpcode.Undo ? Token : EmptyToken;
        var payload = opcode == VoiceEditTargetOpcode.Apply ? Encoding.UTF8.GetBytes("candidate") : [];
        Assert.Equal(opcode, VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(opcode, 1, status, token, payload)).Opcode);
    }

    [Fact]
    public void TestRequestsUseDocumentAndSelectionPayloadShapes()
    {
        var document = VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.TestDocument, 1, VoiceEditTargetStatus.Request, EmptyToken, Encoding.UTF8.GetBytes("doc")));
        var selection = VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.TestSelection, 1, VoiceEditTargetStatus.Request, EmptyToken, new byte[8]));
        Assert.Equal(3, document.Payload.Length);
        Assert.Equal(8, selection.Payload.Length);
        var empty = VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.TestDocument, 1, VoiceEditTargetStatus.Request, EmptyToken, []));
        Assert.Empty(empty.Payload);
    }

    [Fact]
    public void UndoResponseHasZeroTokenAndFailuresAreEmptyAndTokenless()
    {
        var undone = VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Undo, 2, VoiceEditTargetStatus.Undone, EmptyToken, []));
        Assert.Equal(VoiceEditTargetStatus.Undone, undone.Status);
        foreach (var opcode in new[] { VoiceEditTargetOpcode.Capture, VoiceEditTargetOpcode.Apply,
            VoiceEditTargetOpcode.Undo, VoiceEditTargetOpcode.Revoke, VoiceEditTargetOpcode.Close })
        foreach (var status in new[] { VoiceEditTargetStatus.InvalidRequest, VoiceEditTargetStatus.NoSelection,
            VoiceEditTargetStatus.Stale, VoiceEditTargetStatus.Unsupported, VoiceEditTargetStatus.Limit,
            VoiceEditTargetStatus.OutcomeUnknown })
        {
            var decoded = VoiceEditTargetWire.Decode(VoiceEditTargetWire.Encode(opcode, 2, status, EmptyToken, []));
            Assert.Equal(EmptyToken, decoded.Token);
            Assert.Empty(decoded.Payload);
        }
    }

    [Fact]
    public void RejectsBadLengthMagicVersionReservedAndPayloadLength()
    {
        var frame = VoiceEditTargetWire.Encode(VoiceEditTargetOpcode.Capture, 1, VoiceEditTargetStatus.Request, EmptyToken, []);
        foreach (var mutate in new Action<byte[]>[]
        {
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(bytes, 41),
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 0),
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), 2),
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 1),
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), 1)
        })
        {
            var copy = frame.ToArray(); mutate(copy);
            Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Decode(copy));
        }
    }

    [Fact]
    public void RejectsInvalidUtf8NulAndInvalidSemanticTokenOrSequence()
    {
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Apply, 1, VoiceEditTargetStatus.Request, Token, [0xC3, 0x28]));
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Apply, 1, VoiceEditTargetStatus.Request, Token, [1, 0]));
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Capture, 0, VoiceEditTargetStatus.Request, EmptyToken, []));
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.Apply, 1, VoiceEditTargetStatus.Request, EmptyToken, Encoding.UTF8.GetBytes("x")));
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.Encode(
            VoiceEditTargetOpcode.TestSelection, 1, VoiceEditTargetStatus.Request, EmptyToken, new byte[7]));
    }

    [Fact]
    public void StrictTextHelperRejectsMalformedUtf8AndNul()
    {
        Assert.Equal("hello", VoiceEditTargetWire.GetTextStrict("hello"u8));
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.GetTextStrict([0xE2, 0x28, 0xA1]));
        Assert.Throws<InvalidDataException>(() => VoiceEditTargetWire.GetTextStrict([0x61, 0]));
    }
}
