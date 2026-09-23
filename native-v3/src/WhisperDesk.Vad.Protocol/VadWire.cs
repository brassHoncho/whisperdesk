using System.Buffers.Binary;

namespace WhisperDesk.Vad.Protocol;

internal sealed class VadProtocolException : Exception
{
    internal VadProtocolException() : base("The VAD protocol failed validation.") { }
}

internal enum VadMessageKind : ushort
{
    Hello = 1, Ready = 2, Start = 3, Started = 4, Infer = 5, Result = 6,
    End = 7, Ended = 8, Cancel = 9, Cancelled = 10, Shutdown = 11, Bye = 12, Error = 13,
}

internal enum VadErrorCode : ushort
{
    ProtocolError = 1, ModelUnavailable = 2, RuntimeUnavailable = 3, InferenceFailed = 4,
}

internal abstract class VadMessage(VadMessageKind kind, ulong requestId, Guid sessionId)
{
    internal VadMessageKind Kind { get; } = kind;
    internal ulong RequestId { get; } = requestId;
    internal Guid SessionId { get; } = sessionId;
    public sealed override string ToString() => $"{GetType().Name}([redacted])";
}

internal sealed class VadIdentityMessage : VadMessage
{
    private readonly byte[] _hash;
    internal VadIdentityMessage(VadMessageKind kind, ulong requestId, Guid sessionId,
        uint modelBytes, ReadOnlySpan<byte> hash, uint sampleRate, ushort windowSamples)
        : base(kind, requestId, sessionId)
    {
        if (hash.Length != 32) throw new VadProtocolException();
        _hash = hash.ToArray();
        ModelBytes = modelBytes; SampleRate = sampleRate; WindowSamples = windowSamples;
    }
    internal uint ModelBytes { get; }
    internal uint SampleRate { get; }
    internal ushort WindowSamples { get; }
    internal byte[] Hash => (byte[])_hash.Clone();
    internal ReadOnlySpan<byte> HashSpan => _hash;
}

internal sealed class VadSignalMessage(VadMessageKind kind, ulong requestId, Guid sessionId)
    : VadMessage(kind, requestId, sessionId);

internal sealed class VadInferMessage : VadMessage
{
    private readonly float[] _samples;
    internal VadInferMessage(ulong requestId, Guid sessionId, ulong frameSequence, ulong sampleOffset,
        ushort realSamples, ReadOnlySpan<float> samples) : base(VadMessageKind.Infer, requestId, sessionId)
    {
        if (samples.Length != VadModelIdentity.WindowSamples) throw new VadProtocolException();
        _samples = samples.ToArray();
        FrameSequence = frameSequence; SampleOffset = sampleOffset; RealSamples = realSamples;
    }
    internal ulong FrameSequence { get; }
    internal ulong SampleOffset { get; }
    internal ushort RealSamples { get; }
    internal float[] Samples => (float[])_samples.Clone();
    internal ReadOnlySpan<float> SamplesSpan => _samples;
}

internal sealed class VadResultMessage(ulong requestId, Guid sessionId, ulong frameSequence,
    ulong sampleOffset, ushort realSamples, float probability) : VadMessage(VadMessageKind.Result, requestId, sessionId)
{
    internal ulong FrameSequence { get; } = frameSequence;
    internal ulong SampleOffset { get; } = sampleOffset;
    internal ushort RealSamples { get; } = realSamples;
    internal float Probability { get; } = probability;
}

internal sealed class VadEndMessage(VadMessageKind kind, ulong requestId, Guid sessionId, ulong realSampleCount)
    : VadMessage(kind, requestId, sessionId)
{
    internal ulong RealSampleCount { get; } = realSampleCount;
}

internal sealed class VadErrorMessage(ulong requestId, Guid sessionId, VadErrorCode code)
    : VadMessage(VadMessageKind.Error, requestId, sessionId)
{
    internal VadErrorCode Code { get; } = code;
}

internal static class VadWire
{
    internal const int MinimumBodyBytes = 32, MaximumBodyBytes = 8192;

    /// <summary>
    /// Returns a newly owned BODY ONLY, without the transport length prefix.
    /// Enforces static structure, not peer state. Future host/client must start request ID 1,
    /// advance each command exactly once, echo correlation, allow one session, reject inference
    /// after a partial window, and reconcile End's real count. Padding is never real audio.
    /// </summary>
    internal static byte[] Encode(VadMessage message)
    {
        Validate(message);
        var body = new byte[MinimumBodyBytes + PayloadSize(message.Kind)];
        "WDVD"u8.CopyTo(body);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), (ushort)message.Kind);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(8), message.RequestId);
        if (!message.SessionId.TryWriteBytes(body.AsSpan(16, 16), bigEndian: true, out var written) || written != 16)
            throw new VadProtocolException();
        var payload = body.AsSpan(MinimumBodyBytes);
        switch (message)
        {
            case VadIdentityMessage identity:
                BinaryPrimitives.WriteUInt32LittleEndian(payload, identity.ModelBytes);
                identity.HashSpan.CopyTo(payload[4..36]);
                BinaryPrimitives.WriteUInt32LittleEndian(payload[36..], identity.SampleRate);
                BinaryPrimitives.WriteUInt16LittleEndian(payload[40..], identity.WindowSamples);
                break;
            case VadInferMessage infer:
                WritePosition(payload, infer.FrameSequence, infer.SampleOffset, infer.RealSamples);
                for (var i = 0; i < VadModelIdentity.WindowSamples; i++)
                    BinaryPrimitives.WriteSingleLittleEndian(payload[(18 + i * 4)..], infer.SamplesSpan[i]);
                break;
            case VadResultMessage result:
                WritePosition(payload, result.FrameSequence, result.SampleOffset, result.RealSamples);
                BinaryPrimitives.WriteSingleLittleEndian(payload[18..], result.Probability);
                break;
            case VadEndMessage end:
                BinaryPrimitives.WriteUInt64LittleEndian(payload, end.RealSampleCount);
                break;
            case VadErrorMessage error:
                BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)error.Code);
                break;
        }
        return body;
    }

    /// <summary>Parses one exact body, copying payload ownership; no bytes may trail it.</summary>
    internal static VadMessage Decode(ReadOnlySpan<byte> body)
    {
        if (body.Length is < MinimumBodyBytes or > MaximumBodyBytes ||
            !body[..4].SequenceEqual("WDVD"u8) || BinaryPrimitives.ReadUInt16LittleEndian(body[4..]) != 1)
            throw new VadProtocolException();
        var kind = (VadMessageKind)BinaryPrimitives.ReadUInt16LittleEndian(body[6..]);
        if (body.Length != MinimumBodyBytes + PayloadSize(kind)) throw new VadProtocolException();
        var request = BinaryPrimitives.ReadUInt64LittleEndian(body[8..]);
        var session = new Guid(body.Slice(16, 16), bigEndian: true);
        var payload = body[MinimumBodyBytes..];
        VadMessage message;
        switch (kind)
        {
            case VadMessageKind.Hello or VadMessageKind.Ready:
                message = new VadIdentityMessage(kind, request, session, BinaryPrimitives.ReadUInt32LittleEndian(payload),
                    payload[4..36], BinaryPrimitives.ReadUInt32LittleEndian(payload[36..]), BinaryPrimitives.ReadUInt16LittleEndian(payload[40..]));
                break;
            case VadMessageKind.Infer:
                var samples = new float[VadModelIdentity.WindowSamples];
                for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadSingleLittleEndian(payload[(18 + i * 4)..]);
                message = new VadInferMessage(request, session, BinaryPrimitives.ReadUInt64LittleEndian(payload),
                    BinaryPrimitives.ReadUInt64LittleEndian(payload[8..]), BinaryPrimitives.ReadUInt16LittleEndian(payload[16..]), samples);
                break;
            case VadMessageKind.Result:
                message = new VadResultMessage(request, session, BinaryPrimitives.ReadUInt64LittleEndian(payload),
                    BinaryPrimitives.ReadUInt64LittleEndian(payload[8..]), BinaryPrimitives.ReadUInt16LittleEndian(payload[16..]),
                    BinaryPrimitives.ReadSingleLittleEndian(payload[18..]));
                break;
            case VadMessageKind.End or VadMessageKind.Ended:
                message = new VadEndMessage(kind, request, session, BinaryPrimitives.ReadUInt64LittleEndian(payload));
                break;
            case VadMessageKind.Error:
                message = new VadErrorMessage(request, session, (VadErrorCode)BinaryPrimitives.ReadUInt16LittleEndian(payload));
                break;
            default:
                message = new VadSignalMessage(kind, request, session);
                break;
        }
        Validate(message);
        return message;
    }

    private static int PayloadSize(VadMessageKind kind) => kind switch
    {
        VadMessageKind.Hello or VadMessageKind.Ready => 42,
        VadMessageKind.Start or VadMessageKind.Started or VadMessageKind.Cancel or VadMessageKind.Cancelled or
            VadMessageKind.Shutdown or VadMessageKind.Bye => 0,
        VadMessageKind.Infer => 18 + VadModelIdentity.WindowSamples * 4,
        VadMessageKind.Result => 22,
        VadMessageKind.End or VadMessageKind.Ended => 8,
        VadMessageKind.Error => 2,
        _ => throw new VadProtocolException(),
    };

    private static void Validate(VadMessage? message)
    {
        if (message is null || message.RequestId == 0) throw new VadProtocolException();
        _ = PayloadSize(message.Kind);
        if (message.Kind is VadMessageKind.Hello or VadMessageKind.Ready or VadMessageKind.Shutdown or VadMessageKind.Bye)
        {
            if (message.SessionId != Guid.Empty) throw new VadProtocolException();
        }
        else if (message.Kind != VadMessageKind.Error && message.SessionId == Guid.Empty)
            throw new VadProtocolException();
        switch (message)
        {
            case VadIdentityMessage identity when message.Kind is VadMessageKind.Hello or VadMessageKind.Ready:
                if (identity.ModelBytes != VadModelIdentity.ModelBytes || identity.SampleRate != VadModelIdentity.SampleRate ||
                    identity.WindowSamples != VadModelIdentity.WindowSamples || !identity.HashSpan.SequenceEqual(Convert.FromHexString(VadModelIdentity.Sha256)))
                    throw new VadProtocolException();
                break;
            case VadSignalMessage when message.Kind is VadMessageKind.Start or VadMessageKind.Started or VadMessageKind.Cancel or
                VadMessageKind.Cancelled or VadMessageKind.Shutdown or VadMessageKind.Bye:
                break;
            case VadInferMessage infer:
                ValidatePosition(infer.FrameSequence, infer.SampleOffset, infer.RealSamples);
                var samples = infer.SamplesSpan;
                for (var i = 0; i < samples.Length; i++)
                    if (!float.IsFinite(samples[i]) || (i >= infer.RealSamples && samples[i] != 0))
                        throw new VadProtocolException();
                break;
            case VadResultMessage result:
                ValidatePosition(result.FrameSequence, result.SampleOffset, result.RealSamples);
                if (!float.IsFinite(result.Probability) || result.Probability is < 0 or > 1) throw new VadProtocolException();
                break;
            case VadEndMessage end when message.Kind is VadMessageKind.End or VadMessageKind.Ended:
                if (end.RealSampleCount > long.MaxValue) throw new VadProtocolException();
                break;
            case VadErrorMessage error:
                if (error.Code is not (VadErrorCode.ProtocolError or VadErrorCode.ModelUnavailable or VadErrorCode.RuntimeUnavailable or VadErrorCode.InferenceFailed))
                    throw new VadProtocolException();
                break;
            default:
                throw new VadProtocolException();
        }
    }

    private static void ValidatePosition(ulong sequence, ulong offset, ushort realSamples)
    {
        if (realSamples is < 1 or > VadModelIdentity.WindowSamples || offset > long.MaxValue - VadModelIdentity.WindowSamples ||
            sequence > long.MaxValue / VadModelIdentity.WindowSamples || offset != checked(sequence * (ulong)VadModelIdentity.WindowSamples))
            throw new VadProtocolException();
    }

    private static void WritePosition(Span<byte> payload, ulong sequence, ulong offset, ushort realSamples)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(payload, sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[8..], offset);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[16..], realSamples);
    }
}
