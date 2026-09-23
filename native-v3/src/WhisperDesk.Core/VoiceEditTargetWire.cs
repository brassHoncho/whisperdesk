using System.Buffers.Binary;
using System.Text;

namespace WhisperDesk.Core;

internal enum VoiceEditTargetOpcode : ushort
{
    Hello = 1, Capture = 2, Apply = 3, Undo = 4, Revoke = 5, Close = 6,
    TestDocument = 100, TestSelection = 101
}

internal enum VoiceEditTargetStatus : ushort
{
    Request = 0, Ready = 1, Captured = 2, Applied = 3, Undone = 4, Revoked = 5,
    Closed = 6, InvalidRequest = 10, NoSelection = 11, Stale = 12,
    Unsupported = 13, Limit = 14, OutcomeUnknown = 15
}

internal sealed class VoiceEditTargetMessage
{
    private readonly byte[] _token;
    private readonly byte[] _payload;

    internal VoiceEditTargetMessage(VoiceEditTargetOpcode opcode, ulong sequence,
        VoiceEditTargetStatus status, byte[] token, byte[] payload)
    {
        Opcode = opcode; Sequence = sequence; Status = status;
        _token = token.ToArray(); _payload = payload.ToArray();
    }

    internal VoiceEditTargetOpcode Opcode { get; }
    internal ulong Sequence { get; }
    internal VoiceEditTargetStatus Status { get; }
    internal byte[] Token => _token.ToArray();
    internal byte[] Payload => _payload.ToArray();
}

internal static class VoiceEditTargetWire
{
    private const uint Magic = 0x45564457;
    private const ushort Version = 1;
    private const int HeaderBytes = 40;
    private const int MaximumPayloadBytes = 16_384;

    internal static byte[] Encode(VoiceEditTargetOpcode opcode, ulong sequence,
        VoiceEditTargetStatus status, ReadOnlySpan<byte> token, ReadOnlySpan<byte> payload)
    {
        Validate(opcode, sequence, status, token, payload);
        var bodyLength = checked(HeaderBytes + payload.Length);
        var result = new byte[4 + bodyLength];
        BinaryPrimitives.WriteUInt32LittleEndian(result, checked((uint)bodyLength));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10), (ushort)opcode);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(12), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(20), (ushort)status);
        token.CopyTo(result.AsSpan(24, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(40), checked((uint)payload.Length));
        payload.CopyTo(result.AsSpan(4 + HeaderBytes));
        return result;
    }

    internal static VoiceEditTargetMessage Decode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4) throw Invalid();
        var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        if (bodyLength > int.MaxValue || frame.Length != 4 + (int)bodyLength || bodyLength < HeaderBytes)
            throw Invalid();
        var body = frame[4..];
        if (BinaryPrimitives.ReadUInt32LittleEndian(body) != Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(body[4..]) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(body[18..]) != 0)
            throw Invalid();
        var opcode = ReadOpcode(BinaryPrimitives.ReadUInt16LittleEndian(body[6..]));
        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(body[8..]);
        var status = ReadStatus(BinaryPrimitives.ReadUInt16LittleEndian(body[16..]));
        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(body[36..]);
        if (payloadLength > MaximumPayloadBytes || payloadLength != body.Length - HeaderBytes)
            throw Invalid();
        var token = body.Slice(20, 16).ToArray();
        var payload = body[HeaderBytes..].ToArray();
        Validate(opcode, sequence, status, token, payload);
        return new VoiceEditTargetMessage(opcode, sequence, status, token, payload);
    }

    internal static string GetTextStrict(ReadOnlySpan<byte> bytes)
    {
        ValidateUtf8(bytes, allowEmpty: false);
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    private static void Validate(VoiceEditTargetOpcode opcode, ulong sequence,
        VoiceEditTargetStatus status, ReadOnlySpan<byte> token, ReadOnlySpan<byte> payload)
    {
        if (token.Length != 16 || payload.Length > MaximumPayloadBytes)
            throw Invalid();
        var tokenEmpty = token.IndexOfAnyExcept((byte)0) < 0;
        if (opcode == VoiceEditTargetOpcode.Hello)
        {
            if (sequence != 0 || status != VoiceEditTargetStatus.Ready || tokenEmpty || payload.Length != 13) throw Invalid();
            var pid = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            var created = BinaryPrimitives.ReadUInt64LittleEndian(payload[4..]);
            if (pid == 0 || pid > int.MaxValue || created == 0 || created > long.MaxValue || payload[12] > 1) throw Invalid();
            return;
        }
        if (sequence == 0) throw Invalid();
        if (!Enum.IsDefined(status)) throw Invalid();
        if (opcode is VoiceEditTargetOpcode.TestDocument or VoiceEditTargetOpcode.TestSelection)
        {
            if (status == VoiceEditTargetStatus.Request)
            { if (!tokenEmpty) throw Invalid(); if (opcode == VoiceEditTargetOpcode.TestSelection && payload.Length != 8) throw Invalid(); if (opcode == VoiceEditTargetOpcode.TestDocument) ValidateUtf8(payload, true); return; }
            if (status is not (VoiceEditTargetStatus.Revoked or VoiceEditTargetStatus.InvalidRequest or VoiceEditTargetStatus.Unsupported or VoiceEditTargetStatus.Limit) || !tokenEmpty || payload.Length != 0) throw Invalid();
            return;
        }
        if (status is VoiceEditTargetStatus.InvalidRequest or VoiceEditTargetStatus.NoSelection or
            VoiceEditTargetStatus.Stale or VoiceEditTargetStatus.Unsupported or VoiceEditTargetStatus.Limit or
            VoiceEditTargetStatus.OutcomeUnknown)
        {
            if (status == VoiceEditTargetStatus.Request || !tokenEmpty || payload.Length != 0) throw Invalid();
            return;
        }
        switch (opcode)
        {
            case VoiceEditTargetOpcode.Capture:
                if (status == VoiceEditTargetStatus.Request) { if (!tokenEmpty || payload.Length != 0) throw Invalid(); }
                else if (status == VoiceEditTargetStatus.Captured) { if (tokenEmpty) throw Invalid(); ValidateUtf8(payload, false); }
                else throw Invalid();
                break;
            case VoiceEditTargetOpcode.Apply:
                if (status == VoiceEditTargetStatus.Request) { if (tokenEmpty) throw Invalid(); ValidateUtf8(payload, false); }
                else if (status != VoiceEditTargetStatus.Applied || tokenEmpty || payload.Length != 0) throw Invalid();
                break;
            case VoiceEditTargetOpcode.Undo:
                if (status == VoiceEditTargetStatus.Request) { if (tokenEmpty || payload.Length != 0) throw Invalid(); }
                else if (status != VoiceEditTargetStatus.Undone || !tokenEmpty || payload.Length != 0) throw Invalid();
                break;
            case VoiceEditTargetOpcode.Revoke:
                if (status == VoiceEditTargetStatus.Request) { if (!tokenEmpty || payload.Length != 0) throw Invalid(); }
                else if (status != VoiceEditTargetStatus.Revoked || !tokenEmpty || payload.Length != 0) throw Invalid();
                break;
            case VoiceEditTargetOpcode.Close:
                if (status == VoiceEditTargetStatus.Request) { if (!tokenEmpty || payload.Length != 0) throw Invalid(); }
                else if (status != VoiceEditTargetStatus.Closed || !tokenEmpty || payload.Length != 0) throw Invalid();
                break;
            default: throw Invalid();
        }
    }

    private static void ValidateUtf8(ReadOnlySpan<byte> bytes, bool allowEmpty)
    {
        if (!allowEmpty && bytes.Length == 0 || bytes.IndexOf((byte)0) >= 0) throw Invalid();
        try { _ = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private static VoiceEditTargetOpcode ReadOpcode(ushort value) => Enum.IsDefined(typeof(VoiceEditTargetOpcode), value) ? (VoiceEditTargetOpcode)value : throw Invalid();
    private static VoiceEditTargetStatus ReadStatus(ushort value) => Enum.IsDefined(typeof(VoiceEditTargetStatus), value) ? (VoiceEditTargetStatus)value : throw Invalid();
    private static InvalidDataException Invalid() => new("Invalid Voice Edit target wire frame.");
}
