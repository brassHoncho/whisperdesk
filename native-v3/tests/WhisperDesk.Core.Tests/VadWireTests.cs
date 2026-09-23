using System.Buffers.Binary;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.Core.Tests;

public sealed class VadWireTests
{
    private static readonly Guid Session = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private const ulong Request = 0x0102030405060708;
    private const string Hash = "1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3";

    // Literal vector catches wrong GUID endianness, integer offsets, version and body-only contract.
    [Fact]
    public void HeaderMatchesIndependentRfcUuidAndLittleEndianRequestVector()
    {
        var body = Convert.FromHexString("5744564401000300080706050403020100112233445566778899AABBCCDDEEFF");
        var message = new VadSignalMessage(VadMessageKind.Start, Request, Session);
        Assert.Equal(body, VadWire.Encode(message));
        var decoded = Assert.IsType<VadSignalMessage>(VadWire.Decode(body));
        Assert.Equal(VadMessageKind.Start, decoded.Kind);
        Assert.Equal(Request, decoded.RequestId);
        Assert.Equal(Session, decoded.SessionId);
    }

    // Freezes actual pinned identity bytes rather than deriving expected bytes from compiled pins.
    [Fact]
    public void HelloMatchesIndependentIdentityVector()
    {
        var body = HelloBody();
        Assert.Equal(body, VadWire.Encode(Identity(VadMessageKind.Hello)));
        var decoded = Assert.IsType<VadIdentityMessage>(VadWire.Decode(body));
        Assert.Equal(2327524u, decoded.ModelBytes);
        Assert.Equal(Convert.FromHexString(Hash), decoded.Hash);
        Assert.Equal(16000u, decoded.SampleRate);
        Assert.Equal((ushort)512, decoded.WindowSamples);
        Assert.Equal(Guid.Empty, decoded.SessionId);
        Assert.Equal(Request, decoded.RequestId);
    }

    // Includes 1, negative zero, -0.5; catches float byte order, padding, window metadata and offsets.
    [Fact]
    public void InferMatchesIndependentFloatAndPartialWindowVector()
    {
        var samples = new float[512]; samples[0] = 1; samples[1] = -0f; samples[2] = -0.5f;
        var body = InferBody();
        Assert.Equal(body, VadWire.Encode(new VadInferMessage(Request, Session, 5, 2560, 3, samples)));
        var message = Assert.IsType<VadInferMessage>(VadWire.Decode(body));
        Assert.Equal(5ul, message.FrameSequence); Assert.Equal(2560ul, message.SampleOffset);
        Assert.Equal((ushort)3, message.RealSamples);
        Assert.Equal(1, message.Samples[0]);
        Assert.Equal(int.MinValue, BitConverter.SingleToInt32Bits(message.Samples[1]));
        Assert.Equal(-0.5f, message.Samples[2]);
        Assert.All(message.Samples.Skip(3), value => Assert.Equal(0f, value));
    }

    [Fact]
    public void ResultAndEndCountMatchIndependentNumericVectors()
    {
        var result = Header(6).Concat(Convert.FromHexString("0500000000000000000A00000000000003000000003F")).ToArray();
        Assert.Equal(result, VadWire.Encode(new VadResultMessage(Request, Session, 5, 2560, 3, .5f)));
        var decoded = Assert.IsType<VadResultMessage>(VadWire.Decode(result));
        Assert.Equal(5ul, decoded.FrameSequence); Assert.Equal(2560ul, decoded.SampleOffset);
        Assert.Equal((ushort)3, decoded.RealSamples); Assert.Equal(.5f, decoded.Probability);
        var ended = Header(8).Concat(Convert.FromHexString("030A000000000000")).ToArray();
        Assert.Equal(ended, VadWire.Encode(new VadEndMessage(VadMessageKind.Ended, Request, Session, 2563)));
        Assert.Equal(2563ul, Assert.IsType<VadEndMessage>(VadWire.Decode(ended)).RealSampleCount);
    }

    // Covers all 13 kinds; supplementary roundtrips are grounded by the independent vectors above.
    [Fact]
    public void AllKindsHaveExactSizesCorrelationAndRedactedPresentation()
    {
        foreach (var (message, expectedLength) in AllMessages())
        {
            var body = VadWire.Encode(message);
            Assert.Equal(expectedLength, body.Length);
            var decoded = VadWire.Decode(body);
            Assert.Equal(message.Kind, decoded.Kind); Assert.Equal(message.RequestId, decoded.RequestId);
            Assert.Equal(message.SessionId, decoded.SessionId);
            Assert.Equal(message.GetType(), decoded.GetType());
            Assert.Equal(body, VadWire.Encode(decoded));
            Assert.DoesNotContain(Session.ToString(), decoded.ToString());
            Assert.DoesNotContain(Request.ToString(), decoded.ToString());
            Assert.DoesNotContain(Hash, decoded.ToString());
            Assert.DoesNotContain("System.Single", decoded.ToString());
            Assert.DoesNotContain("0.1234567", decoded.ToString());
        }
    }

    [Fact]
    public void PayloadOwnershipSurvivesInputGetterAndEncodedBufferMutation()
    {
        var hash = Convert.FromHexString(Hash);
        var hello = new VadIdentityMessage(VadMessageKind.Hello, Request, Guid.Empty, 2327524, hash, 16000, 512);
        hash[0] ^= 1; hello.Hash[0] ^= 1;
        Assert.Equal(HelloBody(), VadWire.Encode(hello));
        var samples = new float[512]; samples[0] = 1; samples[1] = -0f; samples[2] = -.5f;
        var infer = new VadInferMessage(Request, Session, 5, 2560, 3, samples);
        samples[0] = 999; infer.Samples[0] = 888;
        var encoded = VadWire.Encode(infer); encoded[50] ^= 1;
        Assert.Equal(InferBody(), VadWire.Encode(infer));
        var source = InferBody(); var decoded = Assert.IsType<VadInferMessage>(VadWire.Decode(source));
        Array.Clear(source); decoded.Samples[0] = 777;
        Assert.Equal(InferBody(), VadWire.Encode(decoded));
        source = HelloBody(); var decodedIdentity = Assert.IsType<VadIdentityMessage>(VadWire.Decode(source));
        Array.Clear(source); decodedIdentity.Hash[0] ^= 1;
        Assert.Equal(HelloBody(), VadWire.Encode(decodedIdentity));
    }

    [Fact]
    public void FiniteLimitsAndNegativeZeroPaddingAreAdmittedWithoutOrderingPolicy()
    {
        var samples = new float[512]; samples[0] = float.MaxValue; samples[1] = -float.MaxValue; samples[511] = -0f;
        var infer = new VadInferMessage(ulong.MaxValue, Session, 18014398509481982, 9223372036854774784, 2, samples);
        Assert.Equal(infer.FrameSequence, Assert.IsType<VadInferMessage>(VadWire.Decode(VadWire.Encode(infer))).FrameSequence);
        foreach (var probability in new[] { 0f, 1f })
            Assert.Equal(probability, Assert.IsType<VadResultMessage>(VadWire.Decode(VadWire.Encode(
                new VadResultMessage(1, Session, 0, 0, 512, probability)))).Probability);
        foreach (var count in new[] { 0ul, (ulong)long.MaxValue })
            Assert.Equal(count, Assert.IsType<VadEndMessage>(VadWire.Decode(VadWire.Encode(
                new VadEndMessage(VadMessageKind.End, 1, Session, count)))).RealSampleCount);
        // Static codec accepts repeated/out-of-order commands; later peers own correlation state.
        var first = VadWire.Encode(new VadSignalMessage(VadMessageKind.Start, 99, Session));
        Assert.Equal(first, VadWire.Encode(VadWire.Decode(first)));
    }

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public void DecoderRejectsMalformedBodiesWithSanitizedProtocolFailure(string reason, byte[] body)
    {
        var error = Assert.Throws<VadProtocolException>(() => VadWire.Decode(body));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Convert.ToHexString(body), error.Message);
        Assert.DoesNotContain(reason, error.Message);
    }

    public static IEnumerable<object[]> InvalidBodies()
    {
        yield return ["bad magic", Changed(Header(3), 0, 0)];
        yield return ["bad version", Changed(Header(3), 4, 2)];
        yield return ["unknown kind", Changed(Header(3), 6, 14)];
        yield return ["zero kind", Changed(Header(3), 6, 0)];
        var zeroRequest = Header(3); zeroRequest.AsSpan(8, 8).Clear(); yield return ["zero request", zeroRequest];
        yield return ["short header", new byte[31]];
        yield return ["oversized body", new byte[8193]];
        foreach (var (message, _) in AllMessages().DistinctBy(pair => pair.Message.Kind))
        {
            // Assemble the valid body independently of the production encoder before length mutation.
            var body = LiteralBody(message.Kind);
            yield return [$"missing byte {message.Kind}", body[..^1]];
            yield return [$"trailing byte {message.Kind}", body.Concat(new byte[1]).ToArray()];
            if (message.Kind != VadMessageKind.Error)
            {
                var misuse = (byte[])body.Clone();
                if (message.SessionId == Guid.Empty) misuse[16] = 1; else misuse.AsSpan(16, 16).Clear();
                yield return [$"UUID misuse {message.Kind}", misuse];
            }
        }
        foreach (var offset in new[] { 32, 36, 68, 72 })
            yield return [$"wrong identity field {offset}", Changed(HelloBody(), offset, 0xFF)];
        yield return ["undefined error enum", Header(13).Concat(new byte[] { 5, 0 }).ToArray()];
        yield return ["zero error enum", Header(13).Concat(new byte[] { 0, 0 }).ToArray()];
        foreach (var kind in new ushort[] { 5, 6 })
        {
            var body = LiteralBody((VadMessageKind)kind);
            foreach (var count in new ushort[] { 0, 513 })
            { var bad = (byte[])body.Clone(); BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(48), count); yield return [$"bad real count {kind}/{count}", bad]; }
            foreach (var (sequence, offset) in new[] { (5ul, 0ul), (0ul, ulong.MaxValue), (ulong.MaxValue, 0ul), (18014398509481983ul, 9223372036854775296ul) })
            { var bad = (byte[])body.Clone(); BinaryPrimitives.WriteUInt64LittleEndian(bad.AsSpan(32), sequence); BinaryPrimitives.WriteUInt64LittleEndian(bad.AsSpan(40), offset); yield return [$"bad sample position {kind}/{sequence}/{offset}", bad]; }
        }
        foreach (var bits in new uint[] { 0x7fc00000, 0x7f800000, 0xff800000 })
        {
            var infer = InferBody(); BinaryPrimitives.WriteUInt32LittleEndian(infer.AsSpan(50), bits); yield return [$"nonfinite sample {bits}", infer];
            var result = LiteralBody(VadMessageKind.Result); BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(50), bits); yield return [$"nonfinite probability {bits}", result];
        }
        foreach (var probability in new[] { -0.01f, 1.01f })
        { var body = LiteralBody(VadMessageKind.Result); BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(50), probability); yield return [$"probability range {probability}", body]; }
        var padding = InferBody(); BinaryPrimitives.WriteSingleLittleEndian(padding.AsSpan(50 + 511 * 4), .1f); yield return ["nonzero padding", padding];
        foreach (var kind in new ushort[] { 7, 8 })
        { var body = Header(kind).Concat(new byte[8]).ToArray(); BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(32), (ulong)long.MaxValue + 1); yield return [$"end count overflow {kind}", body]; }
    }

    [Theory]
    [MemberData(nameof(InvalidMessages))]
    public void EncoderEnforcesStaticValidationToo(object value)
    {
        Assert.Throws<VadProtocolException>(() => VadWire.Encode((VadMessage)value));
    }

    public static IEnumerable<object[]> InvalidMessages()
    {
        yield return [new VadSignalMessage(VadMessageKind.Start, 0, Session)];
        yield return [new VadSignalMessage((VadMessageKind)65535, 1, Session)];
        yield return [new VadSignalMessage(VadMessageKind.Infer, 1, Session)];
        foreach (var kind in new[] { VadMessageKind.Start, VadMessageKind.Started, VadMessageKind.Cancel, VadMessageKind.Cancelled })
            yield return [new VadSignalMessage(kind, 1, Guid.Empty)];
        foreach (var kind in new[] { VadMessageKind.Shutdown, VadMessageKind.Bye })
            yield return [new VadSignalMessage(kind, 1, Session)];
        yield return [new VadIdentityMessage(VadMessageKind.Hello, 1, Session, 2327524, Convert.FromHexString(Hash), 16000, 512)];
        yield return [new VadIdentityMessage(VadMessageKind.Start, 1, Guid.Empty, 2327524, Convert.FromHexString(Hash), 16000, 512)];
        yield return [new VadIdentityMessage(VadMessageKind.Ready, 1, Guid.Empty, 1, Convert.FromHexString(Hash), 16000, 512)];
        yield return [new VadIdentityMessage(VadMessageKind.Ready, 1, Guid.Empty, 2327524, new byte[32], 16000, 512)];
        yield return [new VadIdentityMessage(VadMessageKind.Ready, 1, Guid.Empty, 2327524, Convert.FromHexString(Hash), 8000, 512)];
        yield return [new VadIdentityMessage(VadMessageKind.Ready, 1, Guid.Empty, 2327524, Convert.FromHexString(Hash), 16000, 256)];
        yield return [new VadInferMessage(1, Guid.Empty, 0, 0, 512, new float[512])];
        yield return [new VadResultMessage(1, Guid.Empty, 0, 0, 512, 0)];
        foreach (var count in new ushort[] { 0, 513 })
        { yield return [new VadInferMessage(1, Session, 0, 0, count, new float[512])]; yield return [new VadResultMessage(1, Session, 0, 0, count, 0)]; }
        foreach (var (sequence, offset) in new[] { (1ul, 0ul), (0ul, ulong.MaxValue), (ulong.MaxValue, 0ul), (18014398509481983ul, 9223372036854775296ul) })
        { yield return [new VadInferMessage(1, Session, sequence, offset, 512, new float[512])]; yield return [new VadResultMessage(1, Session, sequence, offset, 512, 0)]; }
        foreach (var number in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        { var samples = new float[512]; samples[511] = number; yield return [new VadInferMessage(1, Session, 0, 0, 512, samples)]; yield return [new VadResultMessage(1, Session, 0, 0, 512, number)]; }
        var padding = new float[512]; padding[511] = 1; yield return [new VadInferMessage(1, Session, 0, 0, 1, padding)];
        foreach (var probability in new[] { -.01f, 1.01f }) yield return [new VadResultMessage(1, Session, 0, 0, 512, probability)];
        foreach (var kind in new[] { VadMessageKind.End, VadMessageKind.Ended })
        { yield return [new VadEndMessage(kind, 1, Guid.Empty, 0)]; yield return [new VadEndMessage(kind, 1, Session, ulong.MaxValue)]; }
        yield return [new VadEndMessage(VadMessageKind.Start, 1, Session, 0)];
        foreach (var code in new ushort[] { 0, 5 }) yield return [new VadErrorMessage(1, Guid.Empty, (VadErrorCode)code)];
    }

    [Fact]
    public void PayloadConstructionRejectsIncorrectBufferLengths()
    {
        foreach (var count in new[] { 0, 31, 33 }) Assert.Throws<VadProtocolException>(() => new VadIdentityMessage(VadMessageKind.Hello, 1, Guid.Empty, 2327524, new byte[count], 16000, 512));
        foreach (var count in new[] { 0, 511, 513 }) Assert.Throws<VadProtocolException>(() => new VadInferMessage(1, Session, 0, 0, 512, new float[count]));
        Assert.Throws<VadProtocolException>(() => VadWire.Encode(null!));
    }

    private static IEnumerable<(VadMessage Message, int Size)> AllMessages()
    {
        yield return (Identity(VadMessageKind.Hello), 74); yield return (Identity(VadMessageKind.Ready), 74);
        foreach (var kind in new[] { VadMessageKind.Start, VadMessageKind.Started, VadMessageKind.Cancel, VadMessageKind.Cancelled }) yield return (new VadSignalMessage(kind, Request, Session), 32);
        var samples = new float[512]; samples[0] = .1234567f;
        yield return (new VadInferMessage(Request, Session, 5, 2560, 512, samples), 2098);
        yield return (new VadResultMessage(Request, Session, 5, 2560, 3, .5f), 54);
        foreach (var kind in new[] { VadMessageKind.End, VadMessageKind.Ended }) yield return (new VadEndMessage(kind, Request, Session, 2563), 40);
        foreach (var kind in new[] { VadMessageKind.Shutdown, VadMessageKind.Bye }) yield return (new VadSignalMessage(kind, Request, Guid.Empty), 32);
        foreach (var code in Enum.GetValues<VadErrorCode>())
        { yield return (new VadErrorMessage(Request, Guid.Empty, code), 34); yield return (new VadErrorMessage(Request, Session, code), 34); }
    }

    private static VadIdentityMessage Identity(VadMessageKind kind) => new(kind, Request, Guid.Empty, 2327524, Convert.FromHexString(Hash), 16000, 512);
    private static byte[] Header(ushort kind, bool empty = false)
    {
        var header = Convert.FromHexString("5744564401000300080706050403020100112233445566778899AABBCCDDEEFF");
        header[6] = (byte)kind; header[7] = (byte)(kind >> 8);
        if (empty) header.AsSpan(16, 16).Clear();
        return header;
    }
    private static byte[] HelloBody() => Header(1, true).Concat(Convert.FromHexString("E4832300" + Hash + "803E00000002")).ToArray();
    private static byte[] InferBody()
    {
        var body = new byte[2098]; Header(5).CopyTo(body, 0);
        Convert.FromHexString("0500000000000000000A00000000000003000000803F00000080000000BF").CopyTo(body, 32);
        return body;
    }
    private static byte[] LiteralBody(VadMessageKind kind) => kind switch
    {
        VadMessageKind.Hello => HelloBody(),
        VadMessageKind.Ready => Changed(HelloBody(), 6, 2),
        VadMessageKind.Infer => InferBody(),
        VadMessageKind.Result => Header(6).Concat(Convert.FromHexString("0500000000000000000A00000000000003000000003F")).ToArray(),
        VadMessageKind.End or VadMessageKind.Ended => Header((ushort)kind).Concat(Convert.FromHexString("030A000000000000")).ToArray(),
        VadMessageKind.Error => Header(13).Concat(new byte[] { 1, 0 }).ToArray(),
        _ => Header((ushort)kind, kind is VadMessageKind.Shutdown or VadMessageKind.Bye),
    };
    private static byte[] Changed(byte[] body, int offset, byte value) { body[offset] = value; return body; }
}
