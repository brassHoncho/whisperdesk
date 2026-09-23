using System.Buffers.Binary;
using System.Security.Cryptography;

namespace WhisperDesk.Core;

internal sealed class LocalEditProtocolException : Exception
{
    internal LocalEditProtocolException() : base("The local edit protocol failed validation.") { }
}

internal enum LocalEditMessageKind : ushort
{
    Hello = 1,
    Begin = 2,
    Candidate = 3,
    Failure = 4,
    End = 5
}

internal enum LocalEditWireFailure : ushort
{
    InvalidRequest = 1,
    InputTooLarge = 2,
    UnsupportedControlContent = 3,
    ModelUnavailable = 4,
    ModelIdentityMismatch = 5,
    UnsupportedModelOrTemplate = 6,
    ContextLimit = 7,
    OutputLimit = 8,
    EmptyCandidate = 9,
    GenerationFailed = 10,
    RuntimeUnavailable = 11
}

internal enum LocalEditEndOutcome : byte
{
    Candidate = 1,
    Failure = 2
}

internal abstract class LocalEditPeerMessage
{
    protected LocalEditPeerMessage(LocalEditMessageKind kind, Guid sessionId, Guid attemptId, uint sequence)
    {
        Kind = kind;
        SessionId = sessionId;
        AttemptId = attemptId;
        Sequence = sequence;
    }
    internal LocalEditMessageKind Kind { get; }
    internal Guid SessionId { get; }
    internal Guid AttemptId { get; }
    internal uint Sequence { get; }
    public override string ToString() => $"{GetType().Name}([redacted])";
}

internal sealed class LocalEditHello : LocalEditPeerMessage
{
    private readonly byte[] _enginePin;
    private readonly byte[] _helperBuildIdentity;
    internal LocalEditHello(Guid sessionId, Guid attemptId, byte[] enginePin, byte[] helperBuildIdentity)
        : base(LocalEditMessageKind.Hello, sessionId, attemptId, 0)
    {
        _enginePin = enginePin.ToArray();
        _helperBuildIdentity = helperBuildIdentity.ToArray();
    }
    internal byte[] EnginePin => _enginePin.ToArray();
    internal byte[] HelperBuildIdentity => _helperBuildIdentity.ToArray();
}

internal sealed class LocalEditWireCandidate : LocalEditPeerMessage
{
    private readonly byte[] _actualModelSha256;
    private readonly byte[] _actualTemplateSha256;
    internal LocalEditWireCandidate(Guid sessionId, Guid attemptId, string text, ulong actualModelBytes,
        byte[] actualModelSha256, byte[] actualTemplateSha256, LocalEditTemplateProfileId templateProfileId,
        uint promptTokenCount, uint generatedTokenCount, LocalEditFinishReason finishReason,
        LocalEditDevice requestedDevice, LocalEditDevice reportedDevice)
        : base(LocalEditMessageKind.Candidate, sessionId, attemptId, 1)
    {
        Text = text;
        ActualModelBytes = actualModelBytes;
        _actualModelSha256 = actualModelSha256.ToArray();
        _actualTemplateSha256 = actualTemplateSha256.ToArray();
        TemplateProfileId = templateProfileId;
        PromptTokenCount = promptTokenCount;
        GeneratedTokenCount = generatedTokenCount;
        FinishReason = finishReason;
        RequestedDevice = requestedDevice;
        ReportedDevice = reportedDevice;
    }
    internal string Text { get; }
    internal ulong ActualModelBytes { get; }
    internal byte[] ActualModelSha256 => _actualModelSha256.ToArray();
    internal byte[] ActualTemplateSha256 => _actualTemplateSha256.ToArray();
    internal LocalEditTemplateProfileId TemplateProfileId { get; }
    internal uint PromptTokenCount { get; }
    internal uint GeneratedTokenCount { get; }
    internal LocalEditFinishReason FinishReason { get; }
    internal LocalEditDevice RequestedDevice { get; }
    internal LocalEditDevice ReportedDevice { get; }
}

internal sealed class LocalEditWireFailureMessage : LocalEditPeerMessage
{
    internal LocalEditWireFailureMessage(Guid sessionId, Guid attemptId, LocalEditWireFailure failure)
        : base(LocalEditMessageKind.Failure, sessionId, attemptId, 1) => Failure = failure;
    internal LocalEditWireFailure Failure { get; }
}

internal sealed class LocalEditWireEnd : LocalEditPeerMessage
{
    private readonly byte[] _candidateSha256;
    internal LocalEditWireEnd(Guid sessionId, Guid attemptId, LocalEditEndOutcome outcome,
        uint candidateByteCount, byte[] candidateSha256, ushort failureCode)
        : base(LocalEditMessageKind.End, sessionId, attemptId, 2)
    {
        Outcome = outcome;
        CandidateByteCount = candidateByteCount;
        _candidateSha256 = candidateSha256.ToArray();
        FailureCode = failureCode;
    }
    internal LocalEditEndOutcome Outcome { get; }
    internal uint CandidateByteCount { get; }
    internal byte[] CandidateSha256 => _candidateSha256.ToArray();
    internal ushort FailureCode { get; }
}

internal sealed class LocalEditWire
{
    internal const int HeaderBytes = 48;
    private const ushort Version = 1;
    private const ushort ProtocolProfile = 1;
    private readonly Stream _stream;

    internal LocalEditWire(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite) throw new ArgumentException("The local edit stream is invalid.", nameof(stream));
        _stream = stream;
    }

    internal async Task<LocalEditPeerMessage> ReadPeerAsync(CancellationToken cancellationToken)
    {
        var header = new byte[HeaderBytes];
        await ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        uint bodyLength;
        try { bodyLength = ValidateHeader(header, peerDirection: true).BodyLength; }
        catch (LocalEditProtocolException) { throw; }
        if (bodyLength > LocalEditLimits.MaximumBodyBytes) throw Invalid();
        var frame = new byte[checked(HeaderBytes + (int)bodyLength)];
        header.CopyTo(frame, 0);
        await ReadExactlyAsync(frame.AsMemory(HeaderBytes), cancellationToken).ConfigureAwait(false);
        return ParsePeerFrame(frame);
    }

    internal async Task WriteBeginAsync(Guid sessionId, Guid attemptId, string source, string instruction,
        LocalEditModelSpec model, CancellationToken cancellationToken)
    {
        var bytes = EncodeBegin(sessionId, attemptId, source, instruction, model.LocalAbsolutePath,
            checked((ulong)model.ExpectedBytes), Convert.FromHexString(model.ExpectedSha256), model.TemplateProfileId);
        await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> ReadEofAsync(CancellationToken cancellationToken)
    {
        var byteBuffer = new byte[1];
        return await _stream.ReadAsync(byteBuffer, cancellationToken).ConfigureAwait(false) == 0;
    }

    internal static LocalEditPeerMessage ParsePeerFrame(ReadOnlySpan<byte> frame)
    {
        try
        {
            if (frame.Length < HeaderBytes) throw Invalid();
            var header = ValidateHeader(frame[..HeaderBytes], peerDirection: true);
            if (header.BodyLength > LocalEditLimits.MaximumBodyBytes ||
                frame.Length != checked(HeaderBytes + (int)header.BodyLength)) throw Invalid();
            var body = frame[HeaderBytes..];
            return header.Kind switch
            {
                LocalEditMessageKind.Hello => ParseHello(header, body),
                LocalEditMessageKind.Candidate => ParseCandidate(header, body),
                LocalEditMessageKind.Failure => ParseFailure(header, body),
                LocalEditMessageKind.End => ParseEnd(header, body),
                _ => throw Invalid()
            };
        }
        catch (LocalEditProtocolException) { throw; }
        catch (Exception error) when (error is ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            throw Invalid();
        }
    }

    internal static byte[] EncodeHello(Guid sessionId, Guid attemptId, ReadOnlySpan<byte> enginePin,
        ReadOnlySpan<byte> helperBuildIdentity)
    {
        if (enginePin.Length != 20 || helperBuildIdentity.Length != 32) throw Invalid();
        var body = new byte[54];
        enginePin.CopyTo(body);
        helperBuildIdentity.CopyTo(body.AsSpan(20));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(52), ProtocolProfile);
        return EncodeFrame(LocalEditMessageKind.Hello, sessionId, attemptId, 0, body);
    }

    internal static byte[] EncodeBegin(Guid sessionId, Guid attemptId, string source, string instruction,
        string path, ulong expectedModelBytes, ReadOnlySpan<byte> expectedSha256,
        LocalEditTemplateProfileId templateProfileId)
    {
        if (expectedModelBytes == 0 || expectedSha256.Length != 32 ||
            !LocalEditValidation.IsKnownTemplate(templateProfileId)) throw Invalid();
        var sourceBytes = LocalEditValidation.EncodeUtf8(source);
        var instructionBytes = LocalEditValidation.EncodeUtf8(instruction);
        var pathBytes = LocalEditValidation.EncodeUtf8(path);
        var length = checked(4 + sourceBytes.Length + 4 + instructionBytes.Length + 4 + pathBytes.Length + 8 + 32 + 2 + 4 + 4 + 4 + 1);
        if (length > LocalEditLimits.MaximumBodyBytes) throw Invalid();
        var body = new byte[length];
        var offset = 0;
        WriteBytes(body, ref offset, sourceBytes);
        WriteBytes(body, ref offset, instructionBytes);
        WriteBytes(body, ref offset, pathBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(offset), expectedModelBytes); offset += 8;
        expectedSha256.CopyTo(body.AsSpan(offset)); offset += 32;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset), (ushort)templateProfileId); offset += 2;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), LocalEditLimits.ContextTokens); offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), LocalEditLimits.GeneratedTokens); offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), LocalEditLimits.CandidateBytes); offset += 4;
        body[offset] = (byte)LocalEditDevice.Cpu;
        return EncodeFrame(LocalEditMessageKind.Begin, sessionId, attemptId, 0, body);
    }

    internal static byte[] EncodeCandidate(Guid sessionId, Guid attemptId, string text, ulong actualModelBytes,
        ReadOnlySpan<byte> actualModelSha256, ReadOnlySpan<byte> actualTemplateSha256,
        LocalEditTemplateProfileId templateProfileId, uint promptTokens, uint generatedTokens,
        LocalEditFinishReason finishReason, LocalEditDevice requestedDevice, LocalEditDevice reportedDevice)
    {
        var textBytes = LocalEditValidation.EncodeUtf8(text);
        if (actualModelBytes == 0 || actualModelSha256.Length != 32 || actualTemplateSha256.Length != 32 ||
            !LocalEditValidation.IsKnownTemplate(templateProfileId) || promptTokens == 0 ||
            generatedTokens is 0 or > LocalEditLimits.GeneratedTokens ||
            (ulong)promptTokens + LocalEditLimits.GeneratedTokens + 1 > LocalEditLimits.ContextTokens ||
            finishReason != LocalEditFinishReason.EndOfGeneration || requestedDevice != LocalEditDevice.Cpu ||
            reportedDevice is not (LocalEditDevice.Cpu or LocalEditDevice.Unverified) ||
            textBytes.Length is 0 or > LocalEditLimits.CandidateBytes || string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
            throw Invalid();
        var body = new byte[checked(4 + textBytes.Length + 8 + 32 + 32 + 2 + 4 + 4 + 1 + 1 + 1)];
        var offset = 0;
        WriteBytes(body, ref offset, textBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(offset), actualModelBytes); offset += 8;
        actualModelSha256.CopyTo(body.AsSpan(offset)); offset += 32;
        actualTemplateSha256.CopyTo(body.AsSpan(offset)); offset += 32;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset), (ushort)templateProfileId); offset += 2;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), promptTokens); offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), generatedTokens); offset += 4;
        body[offset++] = (byte)finishReason;
        body[offset++] = (byte)requestedDevice;
        body[offset] = (byte)reportedDevice;
        return EncodeFrame(LocalEditMessageKind.Candidate, sessionId, attemptId, 1, body);
    }

    internal static byte[] EncodeFailure(Guid sessionId, Guid attemptId, LocalEditWireFailure failure)
    {
        if (!IsKnownFailure(failure)) throw Invalid();
        var body = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)failure);
        return EncodeFrame(LocalEditMessageKind.Failure, sessionId, attemptId, 1, body);
    }

    internal static byte[] EncodeEnd(Guid sessionId, Guid attemptId, LocalEditEndOutcome outcome,
        uint candidateByteCount, ReadOnlySpan<byte> candidateSha256, ushort failureCode)
    {
        if (candidateSha256.Length != 32 || outcome is not (LocalEditEndOutcome.Candidate or LocalEditEndOutcome.Failure)) throw Invalid();
        if (outcome == LocalEditEndOutcome.Candidate)
        {
            if (candidateByteCount is 0 or > LocalEditLimits.CandidateBytes || failureCode != 0) throw Invalid();
        }
        else if (candidateByteCount != 0 || candidateSha256.IndexOfAnyExcept((byte)0) >= 0 || !IsKnownFailure((LocalEditWireFailure)failureCode)) throw Invalid();
        var body = new byte[39];
        body[0] = (byte)outcome;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(1), candidateByteCount);
        candidateSha256.CopyTo(body.AsSpan(5));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(37), failureCode);
        return EncodeFrame(LocalEditMessageKind.End, sessionId, attemptId, 2, body);
    }

    internal static LocalEditStatus MapFailure(LocalEditWireFailure failure) => failure switch
    {
        LocalEditWireFailure.InvalidRequest => LocalEditStatus.InvalidRequest,
        LocalEditWireFailure.InputTooLarge => LocalEditStatus.InputTooLarge,
        LocalEditWireFailure.UnsupportedControlContent => LocalEditStatus.UnsupportedControlContent,
        LocalEditWireFailure.ModelUnavailable => LocalEditStatus.ModelUnavailable,
        LocalEditWireFailure.ModelIdentityMismatch => LocalEditStatus.ModelIdentityMismatch,
        LocalEditWireFailure.UnsupportedModelOrTemplate => LocalEditStatus.UnsupportedModelOrTemplate,
        LocalEditWireFailure.ContextLimit => LocalEditStatus.ContextLimit,
        LocalEditWireFailure.OutputLimit => LocalEditStatus.OutputLimit,
        LocalEditWireFailure.EmptyCandidate => LocalEditStatus.EmptyCandidate,
        LocalEditWireFailure.GenerationFailed => LocalEditStatus.GenerationFailed,
        LocalEditWireFailure.RuntimeUnavailable => LocalEditStatus.RuntimeUnavailable,
        _ => throw Invalid()
    };

    private static LocalEditHello ParseHello(Header header, ReadOnlySpan<byte> body)
    {
        if (header.Sequence != 0 || body.Length != 54 || BinaryPrimitives.ReadUInt16LittleEndian(body[52..]) != ProtocolProfile) throw Invalid();
        return new LocalEditHello(header.SessionId, header.AttemptId, body[..20].ToArray(), body.Slice(20, 32).ToArray());
    }

    private static LocalEditWireCandidate ParseCandidate(Header header, ReadOnlySpan<byte> body)
    {
        if (header.Sequence != 1) throw Invalid();
        var offset = 0;
        var textBytes = ReadBytes(body, ref offset, LocalEditLimits.CandidateBytes, nonempty: true);
        var text = LocalEditValidation.DecodeUtf8(textBytes);
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0') || body.Length - offset != 85) throw Invalid();
        var actualBytes = BinaryPrimitives.ReadUInt64LittleEndian(body[offset..]); offset += 8;
        var model = body.Slice(offset, 32).ToArray(); offset += 32;
        var template = body.Slice(offset, 32).ToArray(); offset += 32;
        var profile = (LocalEditTemplateProfileId)BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]); offset += 2;
        var prompt = BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]); offset += 4;
        var generated = BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]); offset += 4;
        var finish = (LocalEditFinishReason)body[offset++];
        var requested = (LocalEditDevice)body[offset++];
        var reported = (LocalEditDevice)body[offset++];
        if (offset != body.Length || actualBytes == 0 || !LocalEditValidation.IsKnownTemplate(profile) ||
            prompt == 0 || generated is 0 or > LocalEditLimits.GeneratedTokens ||
            (ulong)prompt + LocalEditLimits.GeneratedTokens + 1 > LocalEditLimits.ContextTokens ||
            finish != LocalEditFinishReason.EndOfGeneration || requested != LocalEditDevice.Cpu ||
            reported is not (LocalEditDevice.Cpu or LocalEditDevice.Unverified)) throw Invalid();
        return new LocalEditWireCandidate(header.SessionId, header.AttemptId, text, actualBytes, model, template,
            profile, prompt, generated, finish, requested, reported);
    }

    private static LocalEditWireFailureMessage ParseFailure(Header header, ReadOnlySpan<byte> body)
    {
        if (header.Sequence != 1 || body.Length != 2) throw Invalid();
        var failure = (LocalEditWireFailure)BinaryPrimitives.ReadUInt16LittleEndian(body);
        if (!IsKnownFailure(failure)) throw Invalid();
        return new LocalEditWireFailureMessage(header.SessionId, header.AttemptId, failure);
    }

    private static LocalEditWireEnd ParseEnd(Header header, ReadOnlySpan<byte> body)
    {
        if (header.Sequence != 2 || body.Length != 39) throw Invalid();
        var outcome = (LocalEditEndOutcome)body[0];
        var count = BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
        var digest = body.Slice(5, 32).ToArray();
        var failure = BinaryPrimitives.ReadUInt16LittleEndian(body[37..]);
        if (outcome == LocalEditEndOutcome.Candidate)
        {
            if (count is 0 or > LocalEditLimits.CandidateBytes || failure != 0) throw Invalid();
        }
        else if (outcome == LocalEditEndOutcome.Failure)
        {
            if (count != 0 || digest.AsSpan().IndexOfAnyExcept((byte)0) >= 0 || !IsKnownFailure((LocalEditWireFailure)failure)) throw Invalid();
        }
        else throw Invalid();
        return new LocalEditWireEnd(header.SessionId, header.AttemptId, outcome, count, digest, failure);
    }

    private static Header ValidateHeader(ReadOnlySpan<byte> header, bool peerDirection)
    {
        if (header.Length != HeaderBytes || !header[..4].SequenceEqual("WDEV"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) != Version) throw Invalid();
        var kind = (LocalEditMessageKind)BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        if (!Enum.IsDefined(kind) || (peerDirection && kind == LocalEditMessageKind.Begin)) throw Invalid();
        var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (bodyLength > LocalEditLimits.MaximumBodyBytes) throw Invalid();
        var session = ReadGuid(header.Slice(12, 16));
        var attempt = ReadGuid(header.Slice(28, 16));
        if (session == Guid.Empty || attempt == Guid.Empty) throw Invalid();
        return new Header(kind, bodyLength, session, attempt, BinaryPrimitives.ReadUInt32LittleEndian(header[44..]));
    }

    private static byte[] EncodeFrame(LocalEditMessageKind kind, Guid sessionId, Guid attemptId, uint sequence, ReadOnlySpan<byte> body)
    {
        if (sessionId == Guid.Empty || attemptId == Guid.Empty || body.Length > LocalEditLimits.MaximumBodyBytes) throw Invalid();
        var result = new byte[checked(HeaderBytes + body.Length)];
        "WDEV"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6), (ushort)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), checked((uint)body.Length));
        WriteGuid(sessionId, result.AsSpan(12, 16));
        WriteGuid(attemptId, result.AsSpan(28, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(44), sequence);
        body.CopyTo(result.AsSpan(HeaderBytes));
        return result;
    }

    private async Task ReadExactlyAsync(Memory<byte> target, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < target.Length)
        {
            var read = await _stream.ReadAsync(target[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0) throw Invalid();
            offset += read;
        }
    }

    private static ReadOnlySpan<byte> ReadBytes(ReadOnlySpan<byte> body, ref int offset, int maximum, bool nonempty)
    {
        if (body.Length - offset < 4) throw Invalid();
        var length = BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]); offset += 4;
        if (length > maximum || (nonempty && length == 0) || length > body.Length - offset) throw Invalid();
        var result = body.Slice(offset, checked((int)length)); offset += checked((int)length);
        return result;
    }

    private static void WriteBytes(Span<byte> target, ref int offset, ReadOnlySpan<byte> value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target[offset..], checked((uint)value.Length)); offset += 4;
        value.CopyTo(target[offset..]); offset += value.Length;
    }

    private static bool IsKnownFailure(LocalEditWireFailure failure) => (ushort)failure is >= 1 and <= 11;

    private static void WriteGuid(Guid value, Span<byte> destination)
    {
        if (!value.TryWriteBytes(destination, bigEndian: true, out var written) || written != 16) throw Invalid();
    }

    private static Guid ReadGuid(ReadOnlySpan<byte> bytes) => new(bytes, bigEndian: true);
    private static LocalEditProtocolException Invalid() => new();
    private readonly record struct Header(LocalEditMessageKind Kind, uint BodyLength, Guid SessionId, Guid AttemptId, uint Sequence);
}
